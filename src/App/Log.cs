namespace DeskShelf;

internal static class Log
{
    private static readonly object Gate = new();

    // Called from several threads, often while handling another error: it must never fail.
    // Never pass it anything personal: no calendar links, no file contents.
    public static void Write(string line)
    {
        lock (Gate)
            try
            {
                var file = Path.Combine(Paths.Data, "deskshelf.log");
                if (new FileInfo(file) is { Exists: true, Length: > 500_000 }) File.Move(file, file + ".old", true);
                string safeLine;
                try { safeLine = Context.SecretScrubber.ScrubText(line); }
                catch { safeLine = "[scrub_unavailable]"; }
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {safeLine}{Environment.NewLine}");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
    }
}
