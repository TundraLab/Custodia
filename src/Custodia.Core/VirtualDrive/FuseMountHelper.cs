using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TundraDrive.Core.VirtualDrive;

public static class FuseMountHelper
{
    private const int AfUnix = 1;
    private const int SockStream = 1;
    private const int SockSeqPacket = 5;
    private const int SolSocket = 1;
    private const int ScmRights = 1;
    private const int FSetFd = 2;
    private const int FdCloExec = 1;
    private const int EIntr = 4;

    public static bool IsFuseAvailable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        return File.Exists("/dev/fuse") && !string.IsNullOrWhiteSpace(FindFusermountBinary());
    }

    public static string? FindFusermountBinary()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        foreach (var candidate in new[] { "/usr/bin/fusermount3", "/bin/fusermount3", "/usr/bin/fusermount", "/bin/fusermount" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in new[] { "fusermount3", "fusermount" })
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        return null;
    }

    public static bool IsMountedAt(string mountPath)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(mountPath) || !File.Exists("/proc/self/mountinfo"))
        {
            return false;
        }

        var normalizedTarget = NormalizeMountPath(mountPath);
        try
        {
            foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            {
                var parts = line.Split(' ');
                if (parts.Length < 7)
                {
                    continue;
                }

                var mountPoint = UnescapeMountInfoField(parts[4]);
                if (!string.Equals(NormalizeMountPath(mountPoint), normalizedTarget, StringComparison.Ordinal))
                {
                    continue;
                }

                var sepIndex = Array.IndexOf(parts, "-");
                if (sepIndex < 0 || sepIndex + 2 >= parts.Length)
                {
                    continue;
                }

                var fsType = parts[sepIndex + 1];
                var source = UnescapeMountInfoField(parts[sepIndex + 2]);
                if (string.Equals(fsType, "fuse.custodia", StringComparison.Ordinal) ||
                    (fsType.StartsWith("fuse", StringComparison.Ordinal) &&
                     string.Equals(source, "Custodia", StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    public static bool TryUnmount(string mountPath, bool lazyFallback = true)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(mountPath))
        {
            return false;
        }

        var binary = FindFusermountBinary();
        if (string.IsNullOrWhiteSpace(binary))
        {
            return false;
        }

        if (RunUnmountCommand(binary, "-u", mountPath))
        {
            return true;
        }

        if (lazyFallback && RunUnmountCommand(binary, "-u", "-z", mountPath))
        {
            return true;
        }

        return !IsMountedAt(mountPath);
    }

    public static int MountAndReceiveFuseFd(string mountPoint, out string? error)
    {
        error = null;
        if (!OperatingSystem.IsLinux())
        {
            error = "FUSE is only supported on Linux.";
            return -1;
        }

        var binary = FindFusermountBinary();
        if (string.IsNullOrWhiteSpace(binary))
        {
            error = "fusermount3 was not found.";
            return -1;
        }

        if (!File.Exists("/dev/fuse"))
        {
            error = "/dev/fuse is not available.";
            return -1;
        }

        var fds = new int[2];
        if (socketpair(AfUnix, SockSeqPacket, 0, fds) != 0 &&
            socketpair(AfUnix, SockStream, 0, fds) != 0)
        {
            error = $"socketpair failed (errno={Marshal.GetLastPInvokeError()}).";
            return -1;
        }

        var parentFd = fds[0];
        var childFd = fds[1];
        var pid = 0;
        var spawnSucceeded = false;
        var allocatedPtrs = new List<IntPtr>();

        try
        {
            _ = fcntl(parentFd, FSetFd, FdCloExec);
            _ = fcntl(childFd, FSetFd, 0);

            var argvPtrs = AllocateStringArray(
                [binary, "-o", "fsname=Custodia,subtype=custodia", "--", mountPoint],
                allocatedPtrs);

            var envList = BuildEnvironmentList(childFd);
            var envpPtrs = AllocateStringArray(envList, allocatedPtrs);

            var spawnErr = posix_spawn(out pid, binary, IntPtr.Zero, IntPtr.Zero, argvPtrs, envpPtrs);
            close(childFd);
            childFd = -1;

            if (spawnErr != 0)
            {
                error = $"posix_spawn failed for {binary} (errno={spawnErr}).";
                return -1;
            }

            spawnSucceeded = true;

            var receivedFd = ReceiveFdOverSocket(parentFd, out var recvError);
            if (receivedFd < 0)
            {
                error = recvError;
                return -1;
            }

            return receivedFd;
        }
        finally
        {
            if (childFd >= 0)
            {
                close(childFd);
            }

            if (parentFd >= 0)
            {
                close(parentFd);
            }

            if (spawnSucceeded && pid > 0)
            {
                waitpid(pid, out _, 0);
            }

            foreach (var ptr in allocatedPtrs)
            {
                if (ptr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }
        }
    }

    private static int ReceiveFdOverSocket(int sockFd, out string? error)
    {
        error = null;
        var dataBuf = Marshal.AllocHGlobal(1);
        var iovPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Iovec>());
        var controlSize = 64;
        var controlPtr = Marshal.AllocHGlobal(controlSize);

        try
        {
            for (var i = 0; i < controlSize; i++)
            {
                Marshal.WriteByte(controlPtr, i, 0);
            }

            var iov = new Iovec
            {
                Base = dataBuf,
                Len = (UIntPtr)1
            };
            Marshal.StructureToPtr(iov, iovPtr, fDeleteOld: false);

            var msg = new MsgHdr
            {
                MsgName = IntPtr.Zero,
                MsgNamelen = 0,
                MsgIov = iovPtr,
                MsgIovlen = (UIntPtr)1,
                MsgControl = controlPtr,
                MsgControllen = (UIntPtr)controlSize,
                MsgFlags = 0
            };

            long bytes;
            do
            {
                bytes = recvmsg(sockFd, ref msg, 0);
            }
            while (bytes < 0 && Marshal.GetLastPInvokeError() == EIntr);

            if (bytes < 0)
            {
                error = $"recvmsg failed (errno={Marshal.GetLastPInvokeError()}).";
                return -1;
            }

            if ((ulong)msg.MsgControllen < 20)
            {
                error = "fusermount3 exited without passing /dev/fuse file descriptor.";
                return -1;
            }

            var cmsgLen = (ulong)Marshal.ReadIntPtr(controlPtr, 0);
            var cmsgLevel = Marshal.ReadInt32(controlPtr, 8);
            var cmsgType = Marshal.ReadInt32(controlPtr, 12);

            if (cmsgLen < 20 || cmsgLevel != SolSocket || cmsgType != ScmRights)
            {
                error = $"Unexpected control message from fusermount3 (level={cmsgLevel}, type={cmsgType}, len={cmsgLen}).";
                return -1;
            }

            var fd = Marshal.ReadInt32(controlPtr, 16);
            if (fd < 0)
            {
                error = "fusermount3 passed an invalid file descriptor.";
                return -1;
            }

            return fd;
        }
        finally
        {
            Marshal.FreeHGlobal(dataBuf);
            Marshal.FreeHGlobal(iovPtr);
            Marshal.FreeHGlobal(controlPtr);
        }
    }

    private static List<string> BuildEnvironmentList(int commFd)
    {
        var list = new List<string>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            var value = entry.Value?.ToString();
            if (string.IsNullOrWhiteSpace(key) ||
                string.Equals(key, "_FUSE_COMMFD", StringComparison.Ordinal))
            {
                continue;
            }

            list.Add($"{key}={value ?? string.Empty}");
        }

        list.Add($"_FUSE_COMMFD={commFd}");
        return list;
    }

    private static IntPtr[] AllocateStringArray(IReadOnlyList<string> items, List<IntPtr> cleanup)
    {
        var ptrs = new IntPtr[items.Count + 1];
        for (var i = 0; i < items.Count; i++)
        {
            var utf8 = Encoding.UTF8.GetBytes(items[i]);
            var mem = Marshal.AllocHGlobal(utf8.Length + 1);
            Marshal.Copy(utf8, 0, mem, utf8.Length);
            Marshal.WriteByte(mem, utf8.Length, 0);
            cleanup.Add(mem);
            ptrs[i] = mem;
        }

        ptrs[items.Count] = IntPtr.Zero;
        return ptrs;
    }

    private static bool RunUnmountCommand(string binary, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(binary)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            proc.WaitForExit(4000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeMountPath(string path)
    {
        var trimmed = path.Trim();
        return trimmed.Length > 1
            ? trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : trimmed;
    }

    private static string UnescapeMountInfoField(string raw) =>
        raw.Replace("\\040", " ", StringComparison.Ordinal)
            .Replace("\\011", "\t", StringComparison.Ordinal)
            .Replace("\\012", "\n", StringComparison.Ordinal)
            .Replace("\\134", "\\", StringComparison.Ordinal);

    [StructLayout(LayoutKind.Sequential)]
    private struct Iovec
    {
        public IntPtr Base;
        public UIntPtr Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdr
    {
        public IntPtr MsgName;
        public uint MsgNamelen;
        public IntPtr MsgIov;
        public UIntPtr MsgIovlen;
        public IntPtr MsgControl;
        public UIntPtr MsgControllen;
        public int MsgFlags;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int socketpair(int domain, int type, int protocol, int[] sv);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int fd, int cmd, int arg);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int posix_spawn(
        out int pid,
        string path,
        IntPtr fileActions,
        IntPtr attrp,
        IntPtr[] argv,
        IntPtr[] envp);

    [DllImport("libc", SetLastError = true)]
    private static extern long recvmsg(int sockfd, ref MsgHdr msg, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
