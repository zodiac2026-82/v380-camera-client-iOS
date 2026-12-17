namespace V380Cameras;

internal static class CameraLog
{
    public static void Info(string tag, string message) => Console.WriteLine($"{tag}: {message}");
    public static void Warn(string tag, string message) => Console.Error.WriteLine($"{tag}: {message}");
}
