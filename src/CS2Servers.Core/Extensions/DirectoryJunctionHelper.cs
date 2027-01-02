using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CS2Servers.Core.Extensions;

/// <summary>
/// Manages Windows NTFS Directory Junctions (IO_REPARSE_TAG_MOUNT_POINT) without requiring administrator privileges
/// or shelling out to cmd.exe. Always deletes reparse points non-recursively so target directories are never modified.
/// </summary>
public static class DirectoryJunctionHelper
{
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FSCTL_SET_REPARSE_POINT = 0x000900A4;
    private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
    private const int NonInterpretedPathPrefixLength = 4; // "\??\"

    private const int ProcessRedirectionTrustPolicy = 16;
    private const uint EnforceRedirectionTrustFlag = 0x1u;

    private static readonly AsyncLocal<bool?> redirectionGuardOverride = new();
    internal static bool? RedirectionGuardOverrideForTesting
    {
        get => redirectionGuardOverride.Value;
        set => redirectionGuardOverride.Value = value;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessMitigationPolicy(
        IntPtr hProcess,
        int mitigationPolicy,
        out uint lpBuffer,
        UIntPtr dwLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        FileShare dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[] lpInBuffer,
        int nInBufferSize,
        IntPtr lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.Exists)
                return dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint);
            var fileInfo = new FileInfo(path);
            if (fileInfo.Exists)
                return fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint);
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsRedirectionGuardActive()
    {
        if (RedirectionGuardOverrideForTesting is { } forced)
            return forced;

        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            if (GetProcessMitigationPolicy(GetCurrentProcess(), ProcessRedirectionTrustPolicy, out uint flags, (UIntPtr)sizeof(uint)))
                return (flags & EnforceRedirectionTrustFlag) != 0;
        }
        catch
        {
            // Ignore unsupported OS / API failures safely.
        }

        return false;
    }

    public static bool IsBrokenJunction(string path)
    {
        if (!IsReparsePoint(path))
            return false;

        bool targetConfirmedExisting = false;
        try
        {
            var info = new DirectoryInfo(path);
            string? target = info.LinkTarget;
            if (!string.IsNullOrWhiteSpace(target))
            {
                string cleanTarget = target.StartsWith(@"\??\", StringComparison.Ordinal)
                    ? target[4..]
                    : target;
                if (!Path.IsPathRooted(cleanTarget))
                {
                    string? parent = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(parent))
                        cleanTarget = Path.GetFullPath(Path.Combine(parent, cleanTarget));
                }
                if (!Directory.Exists(cleanTarget) && !File.Exists(cleanTarget))
                    return true;
                targetConfirmedExisting = true;
            }

            using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = enumerator.MoveNext();
            return false;
        }
        catch (UnauthorizedAccessException) when (IsRedirectionGuardActive() && targetConfirmedExisting)
        {
            // Target exists on disk; traversal is blocked by Windows RedirectionGuard on this process,
            // so the junction itself is NOT broken.
            return false;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static bool TryDeleteJunctionOnly(string path)
    {
        try
        {
            if (!IsReparsePoint(path))
                return false;
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ToExtendedWin32Path(string fullPath)
    {
        if (OperatingSystem.IsWindows()
            && !fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            && fullPath.Length >= 3
            && char.IsAsciiLetter(fullPath[0])
            && fullPath[1] == ':'
            && fullPath[2] == '\\')
        {
            return @"\\?\" + fullPath;
        }
        return fullPath;
    }

    public static void CreateJunction(string junctionPath, string targetDirectory)
    {
        string fullJunction = Path.GetFullPath(junctionPath);
        string fullTarget = Path.GetFullPath(targetDirectory);
        string cleanTarget = fullTarget.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? fullTarget[4..]
            : fullTarget;

        if (!Directory.Exists(fullTarget))
            throw new DirectoryNotFoundException($"Diretório alvo da junção não encontrado: '{fullTarget}'.");

        if (IsReparsePoint(fullJunction))
            Directory.Delete(fullJunction, recursive: false);
        else if (Directory.Exists(fullJunction))
            SafeDeleteDirectoryPreservingJunctionTargets(fullJunction);

        string? parent = Path.GetDirectoryName(fullJunction);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(fullJunction, cleanTarget);
            return;
        }

        Directory.CreateDirectory(fullJunction);
        try
        {
            using var handle = CreateFileW(
                ToExtendedWin32Path(fullJunction),
                GENERIC_WRITE,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Falha ao abrir '{fullJunction}' para criar junção.");

            string substituteName = @"\??\" + cleanTarget;
            string printName = cleanTarget;
            byte[] subBytes = Encoding.Unicode.GetBytes(substituteName);
            byte[] printBytes = Encoding.Unicode.GetBytes(printName);

            // REPARSE_DATA_BUFFER for MountPoint:
            //   uint   ReparseTag           (4)
            //   ushort ReparseDataLength    (2)
            //   ushort Reserved             (2)
            //   ushort SubstituteNameOffset (2)
            //   ushort SubstituteNameLength (2)
            //   ushort PrintNameOffset      (2)
            //   ushort PrintNameLength      (2)
            //   byte[] PathBuffer: subBytes + \0\0 + printBytes + \0\0
            int pathBufferLength = subBytes.Length + 2 + printBytes.Length + 2;
            int reparseDataLength = 8 + pathBufferLength;
            byte[] buffer = new byte[8 + reparseDataLength];

            BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), IO_REPARSE_TAG_MOUNT_POINT);
            BitConverter.TryWriteBytes(buffer.AsSpan(4, 2), (ushort)reparseDataLength);
            BitConverter.TryWriteBytes(buffer.AsSpan(6, 2), (ushort)0); // Reserved
            BitConverter.TryWriteBytes(buffer.AsSpan(8, 2), (ushort)0); // SubstituteNameOffset
            BitConverter.TryWriteBytes(buffer.AsSpan(10, 2), (ushort)subBytes.Length);
            BitConverter.TryWriteBytes(buffer.AsSpan(12, 2), (ushort)(subBytes.Length + 2)); // PrintNameOffset
            BitConverter.TryWriteBytes(buffer.AsSpan(14, 2), (ushort)printBytes.Length);
            Buffer.BlockCopy(subBytes, 0, buffer, 16, subBytes.Length);
            Buffer.BlockCopy(printBytes, 0, buffer, 16 + subBytes.Length + 2, printBytes.Length);

            bool ok = DeviceIoControl(
                handle,
                FSCTL_SET_REPARSE_POINT,
                buffer,
                buffer.Length,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);

            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Falha ao criar junção NTFS de '{fullJunction}' para '{fullTarget}'.");
        }
        catch
        {
            try
            {
                if (Directory.Exists(fullJunction) && !IsReparsePoint(fullJunction))
                    Directory.Delete(fullJunction, recursive: false);
            }
            catch { }
            throw;
        }
    }

    public static void SafeDeleteDirectoryPreservingJunctionTargets(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return;

        string fullPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullPath))
            return;

        // If the root itself is a junction/symlink, remove only the link.
        if (IsReparsePoint(fullPath))
        {
            Directory.Delete(fullPath, recursive: false);
            return;
        }

        foreach (string subDir in Directory.EnumerateDirectories(fullPath))
        {
            if (IsReparsePoint(subDir))
                Directory.Delete(subDir, recursive: false);
            else
                SafeDeleteDirectoryPreservingJunctionTargets(subDir);
        }

        foreach (string file in Directory.EnumerateFiles(fullPath))
        {
            var attrs = File.GetAttributes(file);
            if (attrs.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            File.Delete(file);
        }

        Directory.Delete(fullPath, recursive: false);
    }

    public static string? TryGetJunctionTarget(string junctionPath)
    {
        try
        {
            var info = new DirectoryInfo(junctionPath);
            if (!info.Exists || !info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
            return info.LinkTarget;
        }
        catch
        {
            return null;
        }
    }
}
