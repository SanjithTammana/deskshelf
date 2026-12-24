namespace DeskShelf;

/// <summary>
/// Where things live. The layout and everything DeskShelf makes are kept apart from the program, so
/// replacing the program with a newer one leaves them alone.
/// </summary>
internal static class Paths
{
    private static string? _data;

    /// <summary>Layout, themes, generated icons, and the originals of anything changed in Windows.</summary>
    public static string Data
    {
        get
        {
            if (_data is null) Use(Environment.GetEnvironmentVariable("DESKSHELF_DATA") is { Length: > 0 } other
                ? other : Path.Combine(Local, "DeskShelf"));
            return _data!;
        }
    }

    public static void Use(string folder) => Directory.CreateDirectory(_data = Path.GetFullPath(folder));

    public static string State => Path.Combine(Data, "board.json");

    /// <summary>Where <c>--install</c> puts the program.</summary>
    public static string InstallFolder => Path.Combine(Local, "Programs", "DeskShelf");

    public static string InstalledExe => Path.Combine(InstallFolder, "DeskShelf.exe");

    private static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
}
