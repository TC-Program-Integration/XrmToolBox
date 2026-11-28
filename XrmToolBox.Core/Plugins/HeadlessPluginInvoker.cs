using McTools.Xrm.Connection;
using Microsoft.Xrm.Sdk;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

namespace XrmToolBox.Core.Plugins
{
    public class HeadlessInvokeRequest
    {
        public Lazy<IXrmToolBoxPlugin, IPluginMetadataExt> Plugin { get; set; }
        public IOrganizationService Service { get; set; }
        public ConnectionDetail ConnectionDetail { get; set; }
        public string ActionName { get; set; } = string.Empty;
        public object Parameter { get; set; }
        public string MessagePayload { get; set; }
        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);
        public Action<string, int?> OnStatusMessage { get; set; }
        public CancellationToken CancellationToken { get; set; }
    }

    public class HeadlessInvokeResult
    {
        public bool CompletedCleanly { get; set; }
        public bool TimedOut { get; set; }
        public bool Cancelled { get; set; }
        public bool ClosedByPlugin { get; set; }
        public int WorkAsyncCount { get; set; }
        public List<string> StatusMessages { get; } = new List<string>();
        public Exception Error { get; set; }
    }

    /// <summary>
    /// Best-effort STA message-pumping host for invoking legacy WinForms IXrmToolBoxPluginControl plugins headlessly.
    /// </summary>
    public class HeadlessPluginInvoker
    {
        public HeadlessInvokeResult Invoke(HeadlessInvokeRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (request.Plugin == null) throw new ArgumentNullException(nameof(request.Plugin));

            var result = new HeadlessInvokeResult();
            using (var finishedSignal = new ManualResetEventSlim(false))
            {
                Exception threadError = null;
                var staThread = new Thread(() =>
                {
                    ApplicationContext appContext = null;
                    WindowsFormsSynchronizationContext syncContext = null;
                    IXrmToolBoxPluginControl control = null;
                    var workAsyncSignalled = false;
                    var activeWorkers = 0;
                    var closeSignalled = false;
                    var statusLock = new object();

                    try
                    {
                        syncContext = new WindowsFormsSynchronizationContext();
                        SynchronizationContext.SetSynchronizationContext(syncContext);
                        appContext = new ApplicationContext();

                        var pluginInstance = request.Plugin.Value;
                        control = pluginInstance.GetControl();
                        var tracksWorkerCompletion = control is PluginControlBase;

                        if (control is PluginControlBase pcb)
                        {
                            pcb.ToolName = request.Plugin.Metadata.Name;
                        }

                        if (control is Control winControl)
                        {
                            // Force handle creation so Control.Invoke/BeginInvoke inside plugins does not throw
                            _ = winControl.Handle;
                        }

                        var settleTimer = new System.Windows.Forms.Timer { Interval = 300 };
                        long lastActivityTicks = DateTime.UtcNow.Ticks;
                        void TouchActivity() => Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);

                        void ExitLoop()
                        {
                            try
                            {
                                settleTimer.Stop();
                                settleTimer.Dispose();
                            }
                            catch { }

                            appContext?.ExitThread();
                        }

                        control.OnCloseTool += (s, e) =>
                        {
                            closeSignalled = true;
                            result.ClosedByPlugin = true;
                            ExitLoop();
                        };

                        control.OnRequestConnection += (s, e) =>
                        {
                            TouchActivity();
                            if (request.Service == null)
                            {
                                threadError = new InvalidOperationException("Plugin requested a Dataverse connection, but no connection was supplied.");
                                ExitLoop();
                                return;
                            }

                            var rcea = e as RequestConnectionEventArgs;
                            control.UpdateConnection(request.Service, request.ConnectionDetail, rcea?.ActionName ?? string.Empty, rcea?.Parameter);
                        };

                        control.OnWorkAsync += (s, e) =>
                        {
                            workAsyncSignalled = true;
                            Interlocked.Increment(ref activeWorkers);
                            lock (statusLock)
                            {
                                result.WorkAsyncCount++;
                            }
                            TouchActivity();
                        };

                        if (control is PluginControlBase workerHost)
                        {
                            workerHost.OnWorkAsyncCompleted += (s, e) =>
                            {
                                Interlocked.Decrement(ref activeWorkers);
                                TouchActivity();
                            };
                        }

                        if (control is IStatusBarMessenger statusMessenger)
                        {
                            statusMessenger.SendMessageToStatusBar += (s, e) =>
                            {
                                TouchActivity();
                                if (!string.IsNullOrEmpty(e.Message))
                                {
                                    lock (statusLock)
                                    {
                                        result.StatusMessages.Add(e.Message);
                                    }
                                }
                                request.OnStatusMessage?.Invoke(e.Message, e.Progress);
                            };
                        }

                        var startedUtc = DateTime.UtcNow;
                        settleTimer.Tick += (s, e) =>
                        {
                            if (request.CancellationToken.IsCancellationRequested)
                            {
                                result.Cancelled = true;
                                ExitLoop();
                                return;
                            }

                            if (DateTime.UtcNow - startedUtc >= request.Timeout)
                            {
                                result.TimedOut = true;
                                ExitLoop();
                                return;
                            }

                            if (tracksWorkerCompletion && Volatile.Read(ref activeWorkers) > 0)
                            {
                                return;
                            }

                            var idleThreshold = workAsyncSignalled
                                ? (tracksWorkerCompletion ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromSeconds(1.5))
                                : TimeSpan.FromMilliseconds(250);
                            var idleElapsed = DateTime.UtcNow - new DateTime(Interlocked.Read(ref lastActivityTicks), DateTimeKind.Utc);
                            if (idleElapsed >= idleThreshold)
                            {
                                result.CompletedCleanly = true;
                                ExitLoop();
                            }
                        };

                        // Post invocation once message loop is running
                        syncContext.Post(_ =>
                        {
                            try
                            {
                                if (request.Service != null)
                                {
                                    control.UpdateConnection(
                                        request.Service,
                                        request.ConnectionDetail,
                                        request.ActionName ?? string.Empty,
                                        request.Parameter);
                                }

                                if (!string.IsNullOrEmpty(request.MessagePayload))
                                {
                                    if (control is IMessageBusHost busHost)
                                    {
                                        busHost.OnIncomingMessage(new MessageBusEventArgs(request.Plugin.Metadata.Name)
                                        {
                                            SourcePlugin = "XrmToolBox.Cli",
                                            TargetArgument = request.MessagePayload
                                        });
                                    }
                                    else
                                    {
                                        throw new NotSupportedException($"Plugin '{request.Plugin.Metadata.Name}' does not implement IMessageBusHost.");
                                    }
                                }

                                TouchActivity();
                                settleTimer.Start();
                            }
                            catch (Exception invokeEx)
                            {
                                threadError = invokeEx;
                                ExitLoop();
                            }
                        }, null);

                        Application.Run(appContext);

                        if (control != null && !closeSignalled)
                        {
                            try
                            {
                                var closeInfo = new PluginCloseInfo(ToolBoxCloseReason.CloseAll) { Silent = true };
                                control.ClosingPlugin(closeInfo);
                            }
                            catch
                            {
                                // Best-effort cleanup on close
                            }
                        }

                        if (control is IDisposable disposable)
                        {
                            try { disposable.Dispose(); } catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        threadError = ex;
                    }
                    finally
                    {
                        try { appContext?.Dispose(); } catch { }
                        try { (syncContext as IDisposable)?.Dispose(); } catch { }
                        finishedSignal.Set();
                    }
                });

                staThread.SetApartmentState(ApartmentState.STA);
                staThread.IsBackground = true;
                staThread.Start();

                var hardWait = request.Timeout > TimeSpan.Zero
                    ? request.Timeout + TimeSpan.FromSeconds(10)
                    : TimeSpan.FromMinutes(6);
                try
                {
                    if (!finishedSignal.Wait(hardWait, request.CancellationToken))
                    {
                        result.TimedOut = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    result.Cancelled = true;
                }
                result.Error = threadError;
                if (threadError == null && !result.TimedOut && !result.Cancelled)
                {
                    result.CompletedCleanly = true;
                }
            }

            return result;
        }
    }
}
