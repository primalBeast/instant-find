using System.IO;

namespace InstantFind.Services;

/// <summary>Result of a metadata-only path probe. Unknown must keep the index row.</summary>
public enum PathProbeResult
{
    Exists,
    Missing,
    Unknown
}

/// <summary>
/// User-mode existence probe. Never opens or hydrates file contents.
/// Missing only when the OS reports the path is gone; any other failure is Unknown.
/// </summary>
public class PathExistenceProbe
{
    public static PathExistenceProbe Default { get; } = new();

    /// <summary>Volume / root is ready for prune and delete decisions.</summary>
    public virtual bool IsRootReady(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return false;

        try
        {
            var trimmed = root.Trim();
            var pathRoot = Path.GetPathRoot(trimmed);
            if (!string.IsNullOrEmpty(pathRoot))
            {
                try
                {
                    var drive = new DriveInfo(pathRoot);
                    if (!drive.IsReady)
                        return false;
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    // Path root is not a drive letter (or DriveInfo failed). Fall through to Directory.Exists.
                }
            }

            return Directory.Exists(trimmed);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Probe a file or directory with <see cref="File.GetAttributes"/> (metadata only).
    /// </summary>
    public virtual PathProbeResult Probe(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return PathProbeResult.Unknown;

        try
        {
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && !IsRootReady(root) && !Directory.Exists(root))
                return PathProbeResult.Unknown;

            _ = File.GetAttributes(path);
            return PathProbeResult.Exists;
        }
        catch (FileNotFoundException)
        {
            return ParentOrRootUnknown(path) ? PathProbeResult.Unknown : PathProbeResult.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return ParentOrRootUnknown(path) ? PathProbeResult.Unknown : PathProbeResult.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return PathProbeResult.Unknown;
        }
        catch
        {
            return PathProbeResult.Unknown;
        }
    }

    /// <summary>True when the parent folder can be listed / probed as Exists.</summary>
    public virtual bool IsParentReachable(string path)
    {
        try
        {
            var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(parent))
            {
                var root = Path.GetPathRoot(path);
                return !string.IsNullOrEmpty(root) && IsRootReady(root);
            }

            return Probe(parent) == PathProbeResult.Exists;
        }
        catch
        {
            return false;
        }
    }

    private bool ParentOrRootUnknown(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && !IsRootReady(root) && Probe(root) != PathProbeResult.Exists)
                return true;

            var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(parent))
                return false;

            var parentResult = ProbeParentAttributes(parent);
            return parentResult != PathProbeResult.Exists;
        }
        catch
        {
            return true;
        }
    }

    private static PathProbeResult ProbeParentAttributes(string parent)
    {
        try
        {
            _ = File.GetAttributes(parent);
            return PathProbeResult.Exists;
        }
        catch (FileNotFoundException)
        {
            return PathProbeResult.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return PathProbeResult.Missing;
        }
        catch
        {
            return PathProbeResult.Unknown;
        }
    }
}
