using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PKS.Infrastructure.Services.Brain.Sessions.Inbox;

public enum UnixFileKind { Other, Regular, Directory, Symlink, Socket }

/// What `lstat` says about a path: its type (the link itself, never its target),
/// owner and permission bits.
public sealed record UnixFileStat(UnixFileKind Kind, uint Uid, uint Mode)
{
    public bool GroupOrOtherWritable => (Mode & 0b000_010_010) != 0; // 0o022
}

/// The few POSIX facts the inbox needs and .NET has no API for. Every failure is
/// a null, and every caller treats null as "deny".
public interface IUnixFs
{
    /// Effective uid of this process, or null when it cannot be known.
    uint? CurrentUid();

    /// `lstat(path)`, or null when the path is missing or cannot be inspected.
    UnixFileStat? Lstat(string path);

    /// Owner uid of a running process, or null when it cannot be known.
    uint? ProcessUid(int pid, string procRoot);
}

/// Linux: `statx(2)` (a stable kernel ABI, unlike `struct stat`). macOS: the
/// `stat`/`ps` binaries. Windows: nothing (the inbox is not available there).
public sealed class UnixFs : IUnixFs
{
    public static readonly UnixFs Instance = new();

    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxType = 0x1, StatxMode = 0x2, StatxUid = 0x8;

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buf);

    public uint? CurrentUid()
    {
        if (OperatingSystem.IsWindows()) return null;
        try { return GetEuid(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    public UnixFileStat? Lstat(string path)
    {
        if (OperatingSystem.IsLinux()) return LinuxLstat(path);
        if (OperatingSystem.IsMacOS()) return MacLstat(path);
        return null;
    }

    public uint? ProcessUid(int pid, string procRoot)
    {
        if (OperatingSystem.IsLinux() || procRoot != "/proc")
            return Lstat(Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture)))?.Uid;
        if (OperatingSystem.IsMacOS())
            return Run("/bin/ps", ["-o", "uid=", "-p", pid.ToString(CultureInfo.InvariantCulture)]) is { } o
                && uint.TryParse(o.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var u) ? u : null;
        return null;
    }

    private static UnixFileStat? LinuxLstat(string path)
    {
        // struct statx: stx_mask u32 @0, stx_uid u32 @20, stx_mode u16 @28; 256 bytes in all.
        var buf = new byte[256];
        try
        {
            if (StatX(AtFdCwd, path, AtSymlinkNoFollow, StatxType | StatxMode | StatxUid, buf) != 0) return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }

        var mask = BitConverter.ToUInt32(buf, 0);
        if ((mask & (StatxType | StatxMode | StatxUid)) != (StatxType | StatxMode | StatxUid)) return null;
        var uid = BitConverter.ToUInt32(buf, 20);
        var mode = (uint)BitConverter.ToUInt16(buf, 28);
        return new UnixFileStat(KindOf(mode), uid, mode & 0xFFF);
    }

    private static UnixFileStat? MacLstat(string path)
    {
        // BSD stat without -L inspects the link itself. %u = uid, %p = octal mode incl. type.
        if (Run("/usr/bin/stat", ["-f", "%u %p", path]) is not { } o) return null;
        var parts = o.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2
            || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)) return null;
        uint mode;
        try { mode = Convert.ToUInt32(parts[1], 8); }
        catch (FormatException) { return null; }
        catch (OverflowException) { return null; }
        return new UnixFileStat(KindOf(mode), uid, mode & 0xFFF);
    }

    private static UnixFileKind KindOf(uint mode) => (mode & 0xF000) switch
    {
        0x8000 => UnixFileKind.Regular,
        0x4000 => UnixFileKind.Directory,
        0xA000 => UnixFileKind.Symlink,
        0xC000 => UnixFileKind.Socket,
        _ => UnixFileKind.Other,
    };

    private static string? Run(string exe, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } return null; }
            return p.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
