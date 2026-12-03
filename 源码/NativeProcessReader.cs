using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace GtnhBackupManager;

/// <summary>
/// Zero-subprocess native Win32 process command-line reader via NtQueryInformationProcess,
/// plus Minecraft instance root inference across MC Java 1.2.2 – 1.21+ launchers.
/// </summary>
public static class NativeProcessReader
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    private static readonly Regex GameDirArgRegex = new(
        @"(?:--gameDir\s+|(?:-Dminecraft\.applet\.TargetDirectory=))(?:\""([^\""]+)\""|'([^']+)'|(\S+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WindowsPathTokenRegex = new(
        @"[A-Za-z]:[\\/][^""'\r\n;]+",
        RegexOptions.Compiled);

    public static bool TryGetProcessCommandLine(int pid, out string commandLine)
    {
        commandLine = string.Empty;
        IntPtr hProc = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (hProc == IntPtr.Zero) return false;

            int bufSize = 4096;
            buffer = Marshal.AllocHGlobal(bufSize);
            int status = NtQueryInformationProcess(hProc, ProcessCommandLineInformation, buffer, bufSize, out int neededSize);

            // STATUS_INFO_LENGTH_MISMATCH (0xC0000004) or STATUS_BUFFER_TOO_SMALL (0xC0000023)
            if ((status == unchecked((int)0xC0000004) || status == unchecked((int)0xC0000023)) && neededSize > bufSize && neededSize <= 1024 * 1024)
            {
                Marshal.FreeHGlobal(buffer);
                bufSize = neededSize;
                buffer = Marshal.AllocHGlobal(bufSize);
                status = NtQueryInformationProcess(hProc, ProcessCommandLineInformation, buffer, bufSize, out _);
            }

            if (status != 0) return false;

            var uStr = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            if (uStr.Length == 0 || uStr.Buffer == IntPtr.Zero) return false;

            commandLine = Marshal.PtrToStringUni(uStr.Buffer, uStr.Length / 2) ?? string.Empty;
            return !string.IsNullOrWhiteSpace(commandLine);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (hProc != IntPtr.Zero) CloseHandle(hProc);
        }
    }

    public static string? TryInferGameRootFromCommandLine(string? commandLine, IEnumerable<string>? knownRoots = null)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || !GameGuard.HasMinecraftSignature(commandLine))
        {
            return null;
        }

        // 1) Explicit --gameDir or -Dminecraft.applet.TargetDirectory=
        var dirMatches = GameDirArgRegex.Matches(commandLine);
        foreach (Match m in dirMatches)
        {
            var raw = m.Groups[1].Success ? m.Groups[1].Value
                : (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
            var candidate = NormalizeRootIfHasSaves(raw);
            if (candidate != null) return candidate;
        }

        // 2) Match against known configured roots (handles legacy 1.2.2 - 1.5.2 or Prism/MultiMC)
        if (knownRoots != null)
        {
            foreach (var root in knownRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                if (GameGuard.IsMatchingMinecraftCommandLine(commandLine, root))
                {
                    var norm = NormalizeRootIfHasSaves(root);
                    if (norm != null) return norm;
                }
            }
        }

        // 3) Scan Windows path tokens (e.g. -Djava.library.path="E:\...\versions\1.2.2\natives") and walk up for saves\
        foreach (Match pm in WindowsPathTokenRegex.Matches(commandLine))
        {
            var token = pm.Value.Trim().Trim('"', '\'');
            // Stop at whitespace if unquoted token grabbed following args
            var spaceIdx = token.IndexOf(" -", StringComparison.Ordinal);
            if (spaceIdx > 0) token = token[..spaceIdx];

            var candidate = WalkUpForSavesRoot(token, maxLevels: 3);
            if (candidate != null) return candidate;
        }

        return null;
    }

    private static string? NormalizeRootIfHasSaves(string rawPath)
    {
        try
        {
            var clean = rawPath.Trim().Trim('"', '\'');
            if (string.IsNullOrWhiteSpace(clean) || !Path.IsPathRooted(clean)) return null;
            var full = Path.GetFullPath(clean).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Directory.Exists(Path.Combine(full, "saves"))) return full;

            foreach (var sub in new[] { "minecraft", ".minecraft" })
            {
                var nested = Path.Combine(full, sub);
                if (Directory.Exists(Path.Combine(nested, "saves"))) return nested;
            }
        }
        catch { }
        return null;
    }

    private static string? WalkUpForSavesRoot(string startPath, int maxLevels)
    {
        try
        {
            var clean = startPath.Trim().Trim('"', '\'');
            if (!Path.IsPathRooted(clean)) return null;
            var cur = new DirectoryInfo(clean);
            for (var i = 0; i <= maxLevels && cur != null; i++)
            {
                if (Directory.Exists(Path.Combine(cur.FullName, "saves")))
                {
                    return cur.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
                cur = cur.Parent;
            }
        }
        catch { }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);
}
