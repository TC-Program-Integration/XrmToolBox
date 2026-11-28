namespace XrmToolBox.Cli.Infrastructure
{
    public static class ExitCodes
    {
        public const int Success = 0;
        public const int GeneralError = 1;
        public const int InvalidArguments = 2;
        public const int NotFound = 3;
        public const int ConnectionFailed = 4;
        public const int SecurityRestricted = 5;
        public const int RestartRequired = 6;
        public const int Cancelled = 130;
    }
}
