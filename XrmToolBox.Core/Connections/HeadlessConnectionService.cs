using McTools.Xrm.Connection;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Tooling.Connector;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using XrmToolBox.Extensibility;

using ToolingAuthType = Microsoft.Xrm.Tooling.Connector.AuthenticationType;

namespace XrmToolBox.Core.Connections
{
    public class SavedConnectionEntry
    {
        public string FileName { get; set; }
        public string FilePath { get; set; }
        public ConnectionFile File { get; set; }
        public ConnectionDetail Detail { get; set; }
    }

    public class ConnectionCreateRequest
    {
        public string Name { get; set; }
        public string FileName { get; set; }
        public string ConnectionString { get; set; }
        public string Url { get; set; }
        public ToolingAuthType AuthType { get; set; } = ToolingAuthType.OAuth;
        public Guid? ClientId { get; set; }
        public string ClientSecret { get; set; }
        public Guid? TenantId { get; set; }
        public string UserName { get; set; }
        public string UserDomain { get; set; }
        public string Password { get; set; }
        public string CertificateThumbprint { get; set; }
        public string HomeRealmUrl { get; set; }
        public string ReplyUrl { get; set; }
        public TimeSpan? Timeout { get; set; }
        public bool SaveSecret { get; set; } = true;
        public bool UseIfd { get; set; }
        public bool UseMfa { get; set; }
    }

    public class ConnectionResolveRequest
    {
        public string ConnectionNameOrId { get; set; }
        public string FileName { get; set; }
        public string ConnectionString { get; set; }
        public string Url { get; set; }
        public ToolingAuthType? AuthType { get; set; }
        public Guid? ClientId { get; set; }
        public string ClientSecret { get; set; }
        public Guid? TenantId { get; set; }
        public string UserName { get; set; }
        public string UserDomain { get; set; }
        public string Password { get; set; }
        public string CertificateThumbprint { get; set; }
        public string HomeRealmUrl { get; set; }
        public string ReplyUrl { get; set; }
        public TimeSpan? Timeout { get; set; }
        public string ImpersonateUserId { get; set; }
        public bool UseMfa { get; set; }
        public Func<ConnectionDetail, string> SecretPromptCallback { get; set; }
    }

    public class ConnectedOrganizationResult
    {
        public IOrganizationService Service { get; set; }
        public ConnectionDetail ConnectionDetail { get; set; }
        public string OrganizationFriendlyName { get; set; }
        public Guid OrganizationId { get; set; }
        public Guid UserId { get; set; }
        public Guid BusinessUnitId { get; set; }
    }

    /// <summary>
    /// Headless management and connection establishment using McTools.Xrm.Connection.
    /// </summary>
    public class HeadlessConnectionService
    {
        public static readonly Guid DefaultOAuthDevAppId = new Guid("51f81489-12ee-4a9e-aaae-a2591f45987d");
        public const string DefaultOAuthRedirectUri = "app://58145B91-0C36-4500-8554-080854F2AC97";

        // Matches sensitive connection string key=value pairs, including quoted semicolons and common aliases.
        private static readonly Regex SecretKeyPattern = new Regex(
            @"(?<prefix>^|;)(?<ws>\s*)(?<key>Password|Pwd|Pass|ClientSecret|Client\s*Secret|Secret|AccessToken|Token|SharedAccessKey|AccountKey)\s*=\s*(?:""(?:[^""]|"""")*""|'(?:[^']|'')*'|[^;]*)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly SemaphoreSlim ConnectGate = new SemaphoreSlim(1, 1);

        private readonly string connectionsDirectoryOverride;

        public HeadlessConnectionService(string connectionsDirectoryOverride = null)
        {
            this.connectionsDirectoryOverride = connectionsDirectoryOverride;
        }

        public string ConnectionsDirectory => connectionsDirectoryOverride ?? Paths.ConnectionsPath;

        public string ConnectionsListFilePath => Path.Combine(ConnectionsDirectory, "MscrmTools.ConnectionsList.xml");

        public IReadOnlyList<ConnectionFile> LoadConnectionFiles()
        {
            EnsureDirectory();
            ConnectionsList.ConnectionsListFilePath = ConnectionsListFilePath;

            var files = ReadConnectionsListFiles();
            foreach (var file in files)
            {
                if (!string.IsNullOrEmpty(file.Path) && File.Exists(file.Path))
                {
                    file.Connections = CrmConnections.LoadFromFile(file.Path);
                    file.ApplyLinkWithConnectionDetails();
                }
                else if (file.Connections == null)
                {
                    file.Connections = new CrmConnections(file.Name ?? "Default");
                }
            }

            return files;
        }

        public IReadOnlyList<SavedConnectionEntry> ListConnections(string fileFilter = null)
        {
            var entries = new List<SavedConnectionEntry>();
            foreach (var file in LoadConnectionFiles())
            {
                if (!string.IsNullOrEmpty(fileFilter) &&
                    !string.Equals(file.Name, fileFilter, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetFileName(file.Path ?? string.Empty), fileFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (file.Connections?.Connections == null) continue;

                foreach (var detail in file.Connections.Connections)
                {
                    entries.Add(new SavedConnectionEntry
                    {
                        FileName = file.Name,
                        FilePath = file.Path,
                        File = file,
                        Detail = detail
                    });
                }
            }

            return entries;
        }

        public SavedConnectionEntry FindSavedConnection(string nameOrId, string fileFilter = null)
        {
            if (string.IsNullOrWhiteSpace(nameOrId))
            {
                return null;
            }

            var all = ListConnections(fileFilter);
            if (Guid.TryParse(nameOrId, out var id) && id != Guid.Empty)
            {
                var byId = all.FirstOrDefault(c => c.Detail.ConnectionId == id);
                if (byId != null) return byId;
            }

            var exact = all.Where(c => string.Equals(c.Detail.ConnectionName, nameOrId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1)
            {
                return exact[0];
            }
            if (exact.Count > 1)
            {
                throw new InvalidOperationException($"Multiple connections named '{nameOrId}' found across files. Specify --file to disambiguate.");
            }

            return null;
        }

        public SavedConnectionEntry AddConnection(ConnectionCreateRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                throw new ArgumentException("Connection name is required.", nameof(request));
            }

            EnsureDirectory();
            ConnectionsList.ConnectionsListFilePath = ConnectionsListFilePath;
            var files = LoadConnectionFiles().ToList();

            ConnectionFile targetFile;
            bool isNewTargetFile = false;
            if (!string.IsNullOrWhiteSpace(request.FileName))
            {
                targetFile = files.FirstOrDefault(f =>
                    string.Equals(f.Name, request.FileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(f.Path ?? string.Empty), request.FileName, StringComparison.OrdinalIgnoreCase));

                if (targetFile == null)
                {
                    var safeName = string.Join("_", request.FileName.Split(Path.GetInvalidFileNameChars()));
                    var newPath = Path.Combine(ConnectionsDirectory, $"ConnectionsList.{safeName}.xml");
                    var newConns = new CrmConnections(request.FileName);
                    targetFile = new ConnectionFile(newConns)
                    {
                        Name = request.FileName,
                        Path = newPath,
                        LastUsed = DateTime.Now
                    };
                    files.Add(targetFile);
                    isNewTargetFile = true;
                }
            }
            else
            {
                targetFile = files.FirstOrDefault();
                if (targetFile == null)
                {
                    var defaultPath = Path.Combine(ConnectionsDirectory, "ConnectionsList.Default.xml");
                    var defaultConns = File.Exists(defaultPath)
                        ? CrmConnections.LoadFromFile(defaultPath)
                        : new CrmConnections("Default");
                    targetFile = new ConnectionFile(defaultConns)
                    {
                        Name = defaultConns.Name ?? "Default",
                        Path = defaultPath,
                        LastUsed = DateTime.Now
                    };
                    files.Add(targetFile);
                    isNewTargetFile = true;
                }
            }

            if (targetFile.Connections.Connections.Any(c =>
                string.Equals(c.ConnectionName, request.Name, StringComparison.OrdinalIgnoreCase)))
            {
                if (isNewTargetFile)
                {
                    files.Remove(targetFile);
                }
                throw new InvalidOperationException($"A connection named '{request.Name}' already exists in '{targetFile.Name}'.");
            }

            var detail = BuildConnectionDetail(request, applySecrets: request.SaveSecret);
            detail.ParentConnectionFile = targetFile;

            targetFile.Connections.Connections.Add(detail);
            targetFile.LastUsed = DateTime.Now;
            targetFile.Connections.SerializeToFile(targetFile.Path);
            SaveConnectionsListFiles(files);

            return new SavedConnectionEntry
            {
                FileName = targetFile.Name,
                FilePath = targetFile.Path,
                File = targetFile,
                Detail = detail
            };
        }

        public SavedConnectionEntry UpdateConnection(
            string nameOrId,
            string fileFilter = null,
            string newName = null,
            string newUrl = null,
            string newTimeout = null,
            bool? useMfa = null,
            Guid? clientId = null,
            string replyUrl = null)
        {
            var entry = FindSavedConnection(nameOrId, fileFilter)
                ?? throw new KeyNotFoundException($"Connection '{nameOrId}' was not found.");

            if (!string.IsNullOrWhiteSpace(newName))
            {
                if (entry.File.Connections.Connections.Any(c =>
                    !ReferenceEquals(c, entry.Detail) &&
                    string.Equals(c.ConnectionName, newName, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException($"A connection named '{newName}' already exists in '{entry.FileName}'.");
                }
                entry.Detail.ConnectionName = newName;
            }

            if (!string.IsNullOrWhiteSpace(newUrl))
            {
                entry.Detail.OriginalUrl = newUrl;
                entry.Detail.OrganizationServiceUrl = newUrl;
                entry.Detail.WebApplicationUrl = newUrl;
            }

            if (!string.IsNullOrWhiteSpace(newTimeout))
            {
                if (!TimeSpan.TryParse(newTimeout, out var ts))
                {
                    throw new ArgumentException($"Invalid timeout '{newTimeout}'. Expected format hh:mm:ss.");
                }
                entry.Detail.Timeout = ts;
            }

            if (useMfa.HasValue)
            {
                entry.Detail.UseMfa = useMfa.Value;
            }

            if (clientId.HasValue)
            {
                entry.Detail.AzureAdAppId = clientId.Value;
            }

            if (!string.IsNullOrWhiteSpace(replyUrl))
            {
                entry.Detail.ReplyUrl = replyUrl;
            }

            PrepareConnectionDetailForAuth(entry.Detail);
            entry.File.Connections.SerializeToFile(entry.FilePath);
            return entry;
        }

        public bool RemoveConnection(string nameOrId, string fileFilter = null)
        {
            var entry = FindSavedConnection(nameOrId, fileFilter);
            if (entry == null)
            {
                return false;
            }

            entry.File.Connections.Connections.Remove(entry.Detail);
            entry.File.Connections.SerializeToFile(entry.FilePath);
            return true;
        }

        public ConnectionDetail BuildEphemeralDetail(ConnectionResolveRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            var connStr = request.ConnectionString ?? Environment.GetEnvironmentVariable("XTB_CONNECTION_STRING");
            if (!string.IsNullOrWhiteSpace(connStr))
            {
                var detail = new ConnectionDetail(true)
                {
                    ConnectionName = "CLI ConnectionString",
                    SavePassword = false
                };
                detail.SetConnectionString(connStr);
                return detail;
            }

            if (!string.IsNullOrWhiteSpace(request.Url))
            {
                var create = new ConnectionCreateRequest
                {
                    Name = "CLI Direct",
                    Url = request.Url,
                    AuthType = request.AuthType ?? (request.ClientId.HasValue && !string.IsNullOrEmpty(request.ClientSecret)
                        ? ToolingAuthType.ClientSecret
                        : ToolingAuthType.OAuth),
                    ClientId = request.ClientId,
                    ClientSecret = request.ClientSecret ?? Environment.GetEnvironmentVariable("XTB_CLIENT_SECRET"),
                    TenantId = request.TenantId,
                    UserName = request.UserName,
                    UserDomain = request.UserDomain,
                    Password = request.Password ?? Environment.GetEnvironmentVariable("XTB_PASSWORD"),
                    CertificateThumbprint = request.CertificateThumbprint,
                    HomeRealmUrl = request.HomeRealmUrl,
                    ReplyUrl = request.ReplyUrl,
                    Timeout = request.Timeout,
                    UseMfa = request.UseMfa,
                    SaveSecret = false
                };
                return BuildConnectionDetail(create, applySecrets: true);
            }

            return null;
        }

        public async Task<ConnectedOrganizationResult> ConnectAsync(
            ConnectionResolveRequest request,
            Action<string> onStepChanged = null,
            bool reuseConnections = false,
            CancellationToken cancellationToken = default)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            ConnectionDetail detail = null;
            if (!string.IsNullOrWhiteSpace(request.ConnectionNameOrId))
            {
                var saved = FindSavedConnection(request.ConnectionNameOrId, request.FileName)
                    ?? throw new KeyNotFoundException($"Saved connection '{request.ConnectionNameOrId}' was not found.");
                detail = (ConnectionDetail)saved.Detail.Clone();
                detail.ParentConnectionFile = saved.File;
            }
            else
            {
                detail = BuildEphemeralDetail(request)
                    ?? throw new InvalidOperationException("No connection specified. Provide --connection, --connection-string, or --url.");
            }

            if (request.UseMfa)
            {
                detail.UseMfa = true;
            }

            var effectivePassword = request.Password ?? Environment.GetEnvironmentVariable("XTB_PASSWORD");
            if (!string.IsNullOrEmpty(effectivePassword))
            {
                detail.SetPassword(effectivePassword, isEncrypted: false);
            }

            var effectiveSecret = request.ClientSecret ?? Environment.GetEnvironmentVariable("XTB_CLIENT_SECRET");
            if (!string.IsNullOrEmpty(effectiveSecret))
            {
                detail.SetClientSecret(effectiveSecret, isEncrypted: false);
            }

            PrepareConnectionDetailForAuth(detail);
            EnsureRequiredSecretOrPassword(detail, request.SecretPromptCallback);

            Guid? impersonateGuid = null;
            if (!string.IsNullOrWhiteSpace(request.ImpersonateUserId))
            {
                if (!Guid.TryParse(request.ImpersonateUserId, out var parsedGuid))
                {
                    throw new ArgumentException($"Impersonation user ID '{request.ImpersonateUserId}' must be a valid GUID.");
                }
                impersonateGuid = parsedGuid;
            }

            return await ConnectDetailInternalAsync(
                detail,
                request.SecretPromptCallback,
                onStepChanged,
                reuseConnections,
                impersonateGuid,
                request.ImpersonateUserId,
                cancellationToken);
        }

        public Task<ConnectedOrganizationResult> ConnectDetailAsync(
            ConnectionDetail detail,
            Func<ConnectionDetail, string> secretPromptCallback = null,
            Action<string> onStepChanged = null,
            bool reuseConnections = false,
            CancellationToken cancellationToken = default)
        {
            return ConnectDetailInternalAsync(
                detail,
                secretPromptCallback,
                onStepChanged,
                reuseConnections,
                impersonateUserId: null,
                impersonateUserLabel: null,
                cancellationToken);
        }

        private async Task<ConnectedOrganizationResult> ConnectDetailInternalAsync(
            ConnectionDetail detail,
            Func<ConnectionDetail, string> secretPromptCallback,
            Action<string> onStepChanged,
            bool reuseConnections,
            Guid? impersonateUserId,
            string impersonateUserLabel,
            CancellationToken cancellationToken)
        {
            if (detail == null) throw new ArgumentNullException(nameof(detail));

            await ConnectGate.WaitAsync(cancellationToken);
            try
            {
                EnsureDirectory();
                ConnectionsList.ConnectionsListFilePath = ConnectionsListFilePath;

                var cManager = ConnectionManager.Instance;
                cManager.FromXrmToolBox = true;
                cManager.ReuseConnections = reuseConnections;

                var tcs = new TaskCompletionSource<ConnectedOrganizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                var correlationToken = Guid.NewGuid();

                void OnStepChanged(object sender, StepChangedEventArgs e)
                {
                    onStepChanged?.Invoke(e.CurrentStep);
                }

                bool OnRequestPassword(object sender, RequestPasswordEventArgs e)
                {
                    if (!ReferenceEquals(e.ConnectionDetail, detail))
                    {
                        return false;
                    }

                    if (secretPromptCallback != null)
                    {
                        var secret = secretPromptCallback(e.ConnectionDetail);
                        if (!string.IsNullOrEmpty(secret))
                        {
                            if (e.ConnectionDetail.NewAuthType == ToolingAuthType.ClientSecret)
                            {
                                e.ConnectionDetail.SetClientSecret(secret, isEncrypted: false);
                            }
                            else
                            {
                                e.ConnectionDetail.SetPassword(secret, isEncrypted: false);
                            }
                            return true;
                        }
                    }

                    return false;
                }

                void OnConnectionSucceed(object sender, ConnectionSucceedEventArgs e)
                {
                    if (!(e.Parameter is Guid id) || id != correlationToken)
                    {
                        return;
                    }

                    var result = new ConnectedOrganizationResult
                    {
                        Service = e.OrganizationService,
                        ConnectionDetail = e.ConnectionDetail,
                        OrganizationFriendlyName = e.ConnectionDetail?.OrganizationFriendlyName ?? e.ConnectionDetail?.Organization
                    };
                    tcs.TrySetResult(result);
                }

                void OnConnectionFailed(object sender, ConnectionFailedEventArgs e)
                {
                    if (!(e.Parameter is Guid id) || id != correlationToken)
                    {
                        return;
                    }

                    tcs.TrySetException(new InvalidOperationException(e.FailureReason ?? "Connection failed."));
                }

                cManager.StepChanged += OnStepChanged;
                cManager.RequestPassword += OnRequestPassword;
                cManager.ConnectionSucceed += OnConnectionSucceed;
                cManager.ConnectionFailed += OnConnectionFailed;

                using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken)))
                {
                    try
                    {
                        await Task.Run(() => cManager.ConnectToServer(new List<ConnectionDetail> { detail }, correlationToken), cancellationToken);
                        var connected = await tcs.Task;

                        if (impersonateUserId.HasValue && connected.ConnectionDetail != null)
                        {
                            connected.ConnectionDetail.Impersonate(impersonateUserId.Value, impersonateUserLabel);
                            if (connected.Service is CrmServiceClient crmSvc && crmSvc.CallerId != impersonateUserId.Value)
                            {
                                crmSvc.CallerId = impersonateUserId.Value;
                            }
                        }

                        if (connected.Service != null)
                        {
                            var whoAmI = (WhoAmIResponse)connected.Service.Execute(new WhoAmIRequest());
                            connected.UserId = whoAmI.UserId;
                            connected.BusinessUnitId = whoAmI.BusinessUnitId;
                            connected.OrganizationId = whoAmI.OrganizationId;
                        }

                        return connected;
                    }
                    finally
                    {
                        cManager.StepChanged -= OnStepChanged;
                        cManager.RequestPassword -= OnRequestPassword;
                        cManager.ConnectionSucceed -= OnConnectionSucceed;
                        cManager.ConnectionFailed -= OnConnectionFailed;
                    }
                }
            }
            finally
            {
                ConnectGate.Release();
            }
        }

        public static string RedactConnectionString(string connectionString)
        {
            if (string.IsNullOrEmpty(connectionString))
            {
                return string.Empty;
            }

            return SecretKeyPattern.Replace(connectionString, "${prefix}${ws}${key}=***");
        }

        private static string StripSecretsFromConnectionString(string connectionString)
        {
            if (string.IsNullOrEmpty(connectionString))
            {
                return string.Empty;
            }

            var matches = SecretKeyPattern.Matches(connectionString);
            if (matches.Count == 0)
            {
                return connectionString;
            }

            var sb = new System.Text.StringBuilder(connectionString.Length);
            var cursor = 0;
            foreach (Match m in matches)
            {
                if (m.Index > cursor)
                {
                    sb.Append(connectionString, cursor, m.Index - cursor);
                }
                cursor = m.Index + m.Length;
            }

            if (cursor < connectionString.Length)
            {
                sb.Append(connectionString, cursor, connectionString.Length - cursor);
            }

            return sb.ToString().TrimStart(';', ' ').TrimEnd(';');
        }

        public static void PrepareConnectionDetailForAuth(ConnectionDetail detail)
        {
            if (detail == null)
            {
                return;
            }

            if (!detail.ConnectionId.HasValue || detail.ConnectionId.Value == Guid.Empty)
            {
                detail.ConnectionId = Guid.NewGuid();
            }

            if (detail.UseConnectionString ||
                !string.IsNullOrWhiteSpace(detail.AzureKeyVaultName) ||
                detail.Certificate != null)
            {
                return;
            }

            if (detail.NewAuthType == ToolingAuthType.OAuth)
            {
                if (!detail.UseMfa && detail.PasswordIsEmpty && detail.ClientSecretIsEmpty)
                {
                    detail.UseMfa = true;
                }

                if (detail.UseMfa)
                {
                    if (detail.AzureAdAppId == Guid.Empty)
                    {
                        detail.AzureAdAppId = DefaultOAuthDevAppId;
                    }

                    if (string.IsNullOrWhiteSpace(detail.ReplyUrl) && detail.AzureAdAppId == DefaultOAuthDevAppId)
                    {
                        detail.ReplyUrl = DefaultOAuthRedirectUri;
                    }
                }
            }
        }

        private static void EnsureRequiredSecretOrPassword(ConnectionDetail detail, Func<ConnectionDetail, string> secretPromptCallback)
        {
            if (secretPromptCallback == null ||
                detail.UseConnectionString ||
                !string.IsNullOrWhiteSpace(detail.AzureKeyVaultName) ||
                detail.Certificate != null)
            {
                return;
            }

            if (detail.NewAuthType == ToolingAuthType.ClientSecret)
            {
                if (detail.ClientSecretIsEmpty)
                {
                    var secret = secretPromptCallback(detail);
                    if (!string.IsNullOrEmpty(secret))
                    {
                        detail.SetClientSecret(secret, isEncrypted: false);
                    }
                }
                return;
            }

            if (detail.NewAuthType == ToolingAuthType.OAuth)
            {
                return;
            }

            var needsPasswordPrompt = detail.PasswordIsEmpty &&
                (detail.NewAuthType != ToolingAuthType.AD || !string.IsNullOrWhiteSpace(detail.UserName));
            if (needsPasswordPrompt)
            {
                var pwd = secretPromptCallback(detail);
                if (!string.IsNullOrEmpty(pwd))
                {
                    detail.SetPassword(pwd, isEncrypted: false);
                }
            }
        }

        private static ConnectionDetail BuildConnectionDetail(ConnectionCreateRequest request, bool applySecrets)
        {
            var detail = new ConnectionDetail(createNewId: true)
            {
                ConnectionName = request.Name,
                SavePassword = request.SaveSecret,
                Timeout = request.Timeout ?? TimeSpan.FromMinutes(2)
            };

            if (!string.IsNullOrWhiteSpace(request.ConnectionString))
            {
                var effectiveConnStr = applySecrets
                    ? request.ConnectionString
                    : StripSecretsFromConnectionString(request.ConnectionString);
                detail.SetConnectionString(effectiveConnStr);
                return detail;
            }

            if (string.IsNullOrWhiteSpace(request.Url))
            {
                throw new ArgumentException("Either --connection-string or --url must be provided.");
            }

            detail.OriginalUrl = request.Url;
            detail.OrganizationServiceUrl = request.Url;
            detail.WebApplicationUrl = request.Url;
            detail.NewAuthType = request.AuthType;
            detail.UseIfd = request.UseIfd || request.AuthType == ToolingAuthType.IFD;
            detail.UseMfa = request.UseMfa;
            detail.HomeRealmUrl = request.HomeRealmUrl;
            detail.ReplyUrl = request.ReplyUrl;
            detail.UserName = request.UserName;
            detail.UserDomain = request.UserDomain;

            if (request.ClientId.HasValue)
            {
                detail.AzureAdAppId = request.ClientId.Value;
            }

            if (request.TenantId.HasValue)
            {
                detail.TenantId = request.TenantId.Value;
            }

            if (!string.IsNullOrWhiteSpace(request.CertificateThumbprint))
            {
                detail.Certificate = new CertificateInfo { Thumbprint = request.CertificateThumbprint };
            }

            if (applySecrets)
            {
                if (!string.IsNullOrEmpty(request.Password))
                {
                    detail.SetPassword(request.Password, isEncrypted: false);
                }

                if (!string.IsNullOrEmpty(request.ClientSecret))
                {
                    detail.SetClientSecret(request.ClientSecret, isEncrypted: false);
                }
            }

            PrepareConnectionDetailForAuth(detail);
            return detail;
        }

        private void EnsureDirectory()
        {
            if (!Directory.Exists(ConnectionsDirectory))
            {
                Directory.CreateDirectory(ConnectionsDirectory);
            }
        }

        private List<ConnectionFile> ReadConnectionsListFiles()
        {
            if (!File.Exists(ConnectionsListFilePath))
            {
                return new List<ConnectionFile>();
            }

            var serializer = new XmlSerializer(typeof(ConnectionsList));
            using (var stream = File.OpenRead(ConnectionsListFilePath))
            {
                var list = (ConnectionsList)serializer.Deserialize(stream);
                return list?.Files ?? new List<ConnectionFile>();
            }
        }

        private void SaveConnectionsListFiles(List<ConnectionFile> files)
        {
            EnsureDirectory();
            var serializer = new XmlSerializer(typeof(ConnectionsList));
            // Always serialize MscrmTools.ConnectionsList.xml directly instead of calling
            // ConnectionsList.Instance.Save(), which caches a process-wide singleton path and
            // invokes ConnectionFile.Save() over the individual connection XML files.
            var temp = (ConnectionsList)Activator.CreateInstance(typeof(ConnectionsList), nonPublic: true);
            temp.Files = files;
            using (var writer = new StreamWriter(ConnectionsListFilePath, false))
            {
                serializer.Serialize(writer, temp);
            }
        }
    }
}
