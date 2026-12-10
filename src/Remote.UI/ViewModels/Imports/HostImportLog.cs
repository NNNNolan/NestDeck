namespace Remote.UI.ViewModels.Imports;

internal static class HostImportLog
{
    public static void Error(string operation, Exception exception)
    {
        for (var current = exception;
             current is not null;
             current = current.InnerException)
        {
            Console.Error.WriteLine(
                "Host import {0} failed [{1}]",
                operation,
                current.GetType().FullName);
            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                Console.Error.WriteLine(current.StackTrace);
            }
        }
    }
}
