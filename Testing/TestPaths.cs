namespace Lightspeed.Testing;

/// <summary>Paths a test writes the Windows way, spelled as the platform
/// running it spells them. On Windows a path is unchanged. Elsewhere the
/// backslashes are the platform's separator and a drive letter is a
/// folder at the root, so <c>C:\music\a.mp3</c> is <c>/C/music/a.mp3</c>:
/// the file name, the folder, and the parent come out of it as they do
/// on Windows. A string holding paths among other text - an opener's
/// "exe:C:\notepad.exe:C:\notes.txt" - has each one changed.</summary>
public static class TestPaths
{
    public static string Native(string path)
    {
        if (OperatingSystem.IsWindows())
            return path;
        path = System.Text.RegularExpressions.Regex.Replace(
            path, @"(?<![A-Za-z])([A-Za-z]):(\\|$)", m => "/" + m.Groups[1].Value + m.Groups[2].Value);
        return path.Replace('\\', Path.DirectorySeparatorChar);
    }
}
