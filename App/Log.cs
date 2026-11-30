namespace App
{
    internal static class Log
    {
        public static void Information(string message) => Console.Out.WriteLine(Format("INF", message));

        public static void Error(string message, Exception? exception = null) => Console.Error.WriteLine(Format("ERR", message, exception));

        public static void Fatal(string message, Exception? exception = null) => Console.Error.WriteLine(Format("FTL", message, exception));

        private static string Format(string level, string message, Exception? exception = null)
        {
            var line = $"[{DateTime.Now:HH:mm:ss} {level}] {message}";
            return exception is null ? line : $"{line}{Environment.NewLine}{exception}";
        }
    }
}
