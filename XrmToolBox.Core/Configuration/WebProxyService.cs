using System;
using System.Net;
using XrmToolBox.Extensibility.Interfaces;

namespace XrmToolBox.Core.Configuration
{
    public static class WebProxyService
    {
        public static void ApplyProxy(IToolLibrarySettings settings)
        {
            if (settings == null)
            {
                return;
            }

            try
            {
                WebRequest.DefaultWebProxy = null;

                if (settings.UseCustomProxy)
                {
                    var webProxy = new WebProxy
                    {
                        Address = new Uri(settings.ProxyAddress, UriKind.Absolute),
                        BypassProxyOnLocal = settings.ByPassProxyOnLocal,
                        UseDefaultCredentials = settings.UseDefaultCredentials
                    };

                    if (!webProxy.UseDefaultCredentials && !string.IsNullOrEmpty(settings.UserName))
                    {
                        var userNamePart = settings.UserName.Split('\\');
                        webProxy.Credentials = new NetworkCredential
                        {
                            Domain = userNamePart.Length == 2 ? userNamePart[0] : null,
                            UserName = userNamePart.Length == 2 ? userNamePart[1] : userNamePart[0],
                            Password = settings.Password
                        };
                    }

                    WebRequest.DefaultWebProxy = webProxy;
                }
                else if (settings.UseInternetExplorerProxy)
                {
                    WebRequest.DefaultWebProxy = WebRequest.GetSystemWebProxy();
                    if (WebRequest.DefaultWebProxy != null && WebRequest.DefaultWebProxy.Credentials == null)
                    {
                        WebRequest.DefaultWebProxy.Credentials = CredentialCache.DefaultCredentials;
                    }
                }
                else
                {
                    WebRequest.DefaultWebProxy = null;
                }
            }
            catch
            {
                // Best-effort proxy configuration matching desktop behavior
            }
        }
    }
}
