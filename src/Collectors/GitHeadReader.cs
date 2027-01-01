using System.Runtime.InteropServices;

namespace DeskShelf.Collectors;

internal sealed record GitRepoInfo(string RepoRoot, string BranchOrHead, bool IsDetached);

/// <summary>
/// Direct .git/HEAD reader (zero git.exe spawns). Supports directory .git/ and gitfile
/// (gitdir: / commondir) for worktrees and submodules.
/// Security (F-S107, F-C02): inspects FILE_ATTRIBUTE_REPARSE_POINT via GetFileAttributesW
/// BEFORE any Exists/FileInfo/Read call, inspects every ancestor directory, and fails CLOSED
/// on any reparse point, UNC path, \\wsl.localhost\, or non-fixed drive.
/// </summary>
internal static class GitHeadReader
{
    private const uint DriveFixed = 3;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const int MaxWalkDepth = 20;
    private const long MaxMetadataFileBytes = 4096;

    public static GitRepoInfo? TryRead(string? startPath)
    {
        if (string.IsNullOrWhiteSpace(startPath)) return null;
        if (!IsSafeLocalFixedNoReparse(startPath)) return null;

        var attrs = GetFileAttributesW(startPath);
        if (attrs == InvalidFileAttributes || (attrs & FileAttributeReparsePoint) != 0) return null;
        var dir = (attrs & FileAttributeDirectory) != 0 ? startPath : Path.GetDirectoryName(startPath);

        for (var depth = 0; depth < MaxWalkDepth && !string.IsNullOrEmpty(dir); depth++)
        {
            if (!IsSafeLocalFixedNoReparse(dir)) return null;
            var gitPath = Path.Combine(dir, ".git");
            var gitAttrs = GetFileAttributesW(gitPath);
            if (gitAttrs != InvalidFileAttributes)
            {
                // Fail closed if .git itself is a symlink/junction/reparse point.
                if ((gitAttrs & FileAttributeReparsePoint) != 0) return null;
                if ((gitAttrs & FileAttributeDirectory) != 0)
                    return ReadHeadFile(dir, gitPath);
                var resolvedGitDir = ResolveGitFile(dir, gitPath);
                return resolvedGitDir is null ? null : ReadHeadFile(dir, resolvedGitDir);
            }
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private static string? ResolveGitFile(string baseDir, string gitFilePath)
    {
        try
        {
            if (!IsSafeLocalFixedNoReparse(gitFilePath)) return null;
            var info = new FileInfo(gitFilePath);
            if (info.Length == 0 || info.Length > MaxMetadataFileBytes) return null;

            var line = File.ReadLines(gitFilePath).FirstOrDefault()?.Trim();
            if (line is null || !line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) return null;
            var rawTarget = line[7..].Trim();
            if (rawTarget.Length == 0 || IsRemoteOrUnc(rawTarget)) return null;

            var full = Path.IsPathRooted(rawTarget) ? Path.GetFullPath(rawTarget) : Path.GetFullPath(Path.Combine(baseDir, rawTarget));
            if (!IsSafeLocalFixedNoReparse(full)) return null;
            var fullAttrs = GetFileAttributesW(full);
            if (fullAttrs == InvalidFileAttributes || (fullAttrs & FileAttributeDirectory) == 0 || (fullAttrs & FileAttributeReparsePoint) != 0)
                return null;

            // Validate commondir if present (bounded size, no reparse point, no UNC).
            var commonDirFile = Path.Combine(full, "commondir");
            var commonAttrs = GetFileAttributesW(commonDirFile);
            if (commonAttrs != InvalidFileAttributes)
            {
                if ((commonAttrs & FileAttributeReparsePoint) != 0) return null;
                var cfi = new FileInfo(commonDirFile);
                if (cfi.Length > MaxMetadataFileBytes) return null;
                var commonRaw = File.ReadLines(commonDirFile).FirstOrDefault()?.Trim();
                if (commonRaw is not null && commonRaw.Length > 0)
                {
                    if (IsRemoteOrUnc(commonRaw)) return null;
                    var commonFull = Path.IsPathRooted(commonRaw) ? Path.GetFullPath(commonRaw) : Path.GetFullPath(Path.Combine(full, commonRaw));
                    if (!IsSafeLocalFixedNoReparse(commonFull)) return null;
                }
            }
            return full;
        }
        catch { return null; }
    }

    private static GitRepoInfo? ReadHeadFile(string repoRoot, string gitDir)
    {
        try
        {
            var headPath = Path.Combine(gitDir, "HEAD");
            if (!IsSafeLocalFixedNoReparse(headPath)) return null;
            var headAttrs = GetFileAttributesW(headPath);
            if (headAttrs == InvalidFileAttributes || (headAttrs & FileAttributeReparsePoint) != 0 || (headAttrs & FileAttributeDirectory) != 0)
                return null;

            var fi = new FileInfo(headPath);
            if (fi.Length == 0 || fi.Length > 1024) return null;

            var content = File.ReadAllText(headPath).Trim();
            if (content.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                return new GitRepoInfo(repoRoot, content["ref: refs/heads/".Length..], false);
            if (content.StartsWith("ref: ", StringComparison.Ordinal))
                return new GitRepoInfo(repoRoot, content["ref: ".Length..], false);
            if (content.Length is >= 7 and <= 64 && content.All(Uri.IsHexDigit))
                return new GitRepoInfo(repoRoot, content[..Math.Min(10, content.Length)], true);
            return null;
        }
        catch { return null; }
    }

    internal static bool IsRemoteOrUnc(string path)
    {
        var p = path.Trim();
        return p.StartsWith(@"\\", StringComparison.Ordinal) ||
               p.StartsWith("//", StringComparison.Ordinal) ||
               p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase) ||
               p.Contains("://", StringComparison.Ordinal);
    }

    internal static bool IsSafeLocalFixedNoReparse(string path)
    {
        if (IsRemoteOrUnc(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }
        if (IsRemoteOrUnc(full)) return false;
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') return false;
        if (GetDriveTypeW(root) != DriveFixed) return false;

        // Check every existing ancestor segment for FILE_ATTRIBUTE_REPARSE_POINT (blocks C:\junction_to_unc\repo\.git).
        var cur = full.TrimEnd('\\', '/');
        while (cur.Length > root.Length)
        {
            var attrs = GetFileAttributesW(cur);
            if (attrs != InvalidFileAttributes && (attrs & FileAttributeReparsePoint) != 0)
                return false;
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || parent == cur) break;
            cur = parent;
        }
        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFileAttributesW(string lpFileName);
}
