using XrmToolBox.Core.Configuration;

namespace XrmToolBox.AppCode
{
    internal class WebProxyHelper
    {
        public static void ApplyProxy()
        {
            WebProxyService.ApplyProxy(Options.Instance);
        }
    }
}