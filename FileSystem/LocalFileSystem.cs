using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// the drives of this computer and network paths of the operating system
    /// </summary>
    public class LocalFileSystem : IFileSystem, IDirectFileSystem
    {
        // ERROR_CLOUD_FILE_ACCESS_DENIED
        private const int c_CloudAccessDenied = unchecked((int)0x8007018B);
        // one folder for each phone that Windows connects without a cable
        private readonly string? m_PhoneFolder;

        public LocalFileSystem() : this(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "CrossDevice") : null)
        {
        }

        /// <param name="phoneFolder">folder with the phones, null: there is none</param>
        public LocalFileSystem(string? phoneFolder) => m_PhoneFolder = phoneFolder;

        private bool IsOnPhone(string path)
        {
            return m_PhoneFolder != null && path.Length > m_PhoneFolder.Length && path[m_PhoneFolder.Length] == Path.DirectorySeparatorChar && path.StartsWith(m_PhoneFolder, StringComparison.OrdinalIgnoreCase);
        }

        private static readonly bool s_IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private const int c_BufferSize = 4096;

        public bool IsCaseSensitive => !s_IsWindows && !RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        #region Query
        public IReadOnlyList<FileSystemRoot> GetRoots()
        {
            List<FileSystemRoot> roots = new List<FileSystemRoot>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || !s_IsWindows && !IsUserMount(drive))
                        continue;
                    string path = drive.RootDirectory.FullName;
                    roots.Add(new FileSystemRoot(path, s_IsWindows ? path.TrimEnd('\\') : path, s_IsWindows ? drive.VolumeLabel : string.Empty,
                                                 drive.TotalSize, drive.AvailableFreeSpace));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // removed in the meantime or locked: not usable
                }
            }
            roots.AddRange(GetPhones());
            return roots;
        }

        private IEnumerable<FileSystemRoot> GetPhones()
        {
            try
            {
                if (m_PhoneFolder == null || !System.IO.Directory.Exists(m_PhoneFolder))
                    return Array.Empty<FileSystemRoot>();
                return System.IO.Directory.GetDirectories(m_PhoneFolder).Select(phone =>
                                                                                {
                                                                                    // beside it are only searches of the Explorer
                                                                                    string storage = Path.Combine(phone, "storage");
                                                                                    return new FileSystemRoot(System.IO.Directory.Exists(storage) ? storage : phone, Path.GetFileName(phone), "Phone (wireless)", 0, 0);
                                                                                }).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return Array.Empty<FileSystemRoot>();
            }
        }

        /// <summary>Unix reports every pseudo file system as a drive</summary>
        private static bool IsUserMount(DriveInfo drive)
        {
            string path = drive.RootDirectory.FullName;
            if (path == "/")
                return true;
            if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable && drive.DriveType != DriveType.Network && drive.DriveType != DriveType.CDRom)
                return false;
            string[] system = { "/proc", "/sys", "/dev", "/run/", "/snap", "/boot", "/var/lib", "/etc" };
            return path.StartsWith("/run/media/", StringComparison.Ordinal) || !system.Any(s => path.StartsWith(s, StringComparison.Ordinal));
        }

        public IReadOnlyList<FileSystemEntry> List(string path, CancellationToken token = default)
        {
            List<FileSystemEntry> entries = new List<FileSystemEntry>();
            foreach (FileSystemInfo info in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                FileSystemEntry? entry = CreateEntry(info);
                if (entry != null)
                    entries.Add(entry);
            }
            return entries;
        }

        public FileSystemEntry? GetEntry(string path)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            return CreateEntry((attributes & FileAttributes.Directory) != 0 ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path));
        }

        private FileSystemEntry? CreateEntry(FileSystemInfo info)
        {
            try
            {
                FileAttributes attributes = info.Attributes;
                // deleted since it was listed
                if ((int)attributes == -1)
                    return null;
                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                // Windows marks everything on a phone, but it can be changed
                if (IsOnPhone(info.FullName))
                    attributes &= ~FileAttributes.ReadOnly;
                bool isLink = (attributes & FileAttributes.ReparsePoint) != 0 && IsLink(info.FullName);
                return new FileSystemEntry(info.Name, info.FullName, isDirectory, info is FileInfo file ? file.Length : 0, info.LastWriteTimeUtc, attributes, isLink, GetUnixMode(info, attributes));
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        private static int? GetUnixMode(FileSystemInfo info, FileAttributes attributes)
        {
#if NET7_0_OR_GREATER
            if (OperatingSystem.IsWindows())
                return null;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                try
                {
                    // the rights of a link itself have no meaning
                    if (info.ResolveLinkTarget(true) is { Exists: true } target)
                        return (int)target.UnixFileMode;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // the target is not accessible
                }
            }
            // -1: the target of a link is missing
            int mode = (int)info.UnixFileMode;
            return mode < 0 ? (int?)null : mode;
#else
            return null;
#endif
        }

        public string? GetParent(string path) => Path.GetDirectoryName(TrimSeparator(path));

        public string GetName(string path)
        {
            string name = Path.GetFileName(TrimSeparator(path));
            return name.Length > 0 ? name : path;
        }

        public string Combine(string directory, string name) => Path.Combine(directory, name);

        private static string TrimSeparator(string path)
        {
            string root = Path.GetPathRoot(path) ?? string.Empty;
            return path.Length > root.Length ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : path;
        }

        public string GetRealPath(string path)
        {
            path = TrimSeparator(Path.GetFullPath(path));
            // the location may not exist yet: resolve the part that does
            string rest = string.Empty;
            string? existing = path;
            while (existing != null && !System.IO.Directory.Exists(existing) && !File.Exists(existing))
            {
                rest = Path.Combine(Path.GetFileName(existing), rest);
                existing = Path.GetDirectoryName(existing);
            }
            if (existing == null)
                return path;
            string real = s_IsWindows ? NativeMethods.GetFinalPath(existing) ?? existing : ResolveUnixPath(existing);
            return rest.Length == 0 ? real : TrimSeparator(Path.Combine(real, rest));
        }

        private static string ResolveUnixPath(string path)
        {
#if NET6_0_OR_GREATER
            string resolved = "/";
            foreach (string part in path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                resolved = Path.Combine(resolved, part);
                if (new FileInfo(resolved).ResolveLinkTarget(true) is { } target)
                    resolved = target.FullName;
            }
            return resolved;
#else
            return path;
#endif
        }

        public bool IsSameVolume(string directory1, string directory2)
        {
            return string.Equals(GetVolume(GetRealPath(directory1)), GetVolume(GetRealPath(directory2)),
                                 IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        private static string GetVolume(string path)
        {
            if (s_IsWindows)
                return NativeMethods.GetVolumeRoot(path) ?? Path.GetPathRoot(path) ?? path;
            string best = "/";
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                string mount = drive.Name.TrimEnd('/');
                if (mount.Length > best.Length && (path == mount || path.StartsWith(mount + "/", StringComparison.Ordinal)))
                    best = mount;
            }
            return best;
        }

        private static bool IsLink(string path)
        {
            // cloud files (OneDrive) are reparse points too, but no links
            return !s_IsWindows || NativeMethods.IsNameSurrogate(path);
        }
        #endregion
        #region Change
        public void CreateDirectory(string path) => System.IO.Directory.CreateDirectory(path);

        public void CopyDirectoryLink(string source, string target)
        {
#if NET6_0_OR_GREATER
            string? linkTarget = new DirectoryInfo(source).LinkTarget;
            if (linkTarget == null)
                throw new IOException($"The target of the link {source} cannot be read");
            System.IO.Directory.CreateSymbolicLink(target, linkTarget);
#else
            throw new IOException($"The directory link {source} cannot be copied");
#endif
        }

        public void DeleteFile(string path) => Delete(path, File.Delete);

        public void DeleteDirectory(string path) => Delete(path, p => System.IO.Directory.Delete(p, false));

        private void Delete(string path, Action<string> delete)
        {
            if (!IsOnPhone(path))
            {
                delete(path);
                return;
            }
            try
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                delete(path);
            }
            catch (IOException ex) when (ex.HResult == c_CloudAccessDenied)
            {
                throw new UnauthorizedAccessException($"Windows does not allow other programs to delete {path} on the phone. Delete it in the Explorer or on the phone.", ex);
            }
        }

        public void Move(FileSystemEntry source, string target, bool overwrite)
        {
            if (overwrite && IsOnPhone(target) && File.Exists(target) && !string.Equals(source.FullPath, target, StringComparison.OrdinalIgnoreCase))
                throw CreateOverwriteProblem(target);
            if (source.IsDirectory)
                System.IO.Directory.Move(source.FullPath, target);
            else
            {
#if NET6_0_OR_GREATER
                File.Move(source.FullPath, target, overwrite);
#else
                if (overwrite && File.Exists(target))
                    File.Replace(source.FullPath, target, null);
                else
                    File.Move(source.FullPath, target);
#endif
            }
        }

        public Stream OpenRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, c_BufferSize, FileOptions.SequentialScan);
        }

        public Stream CreateFile(string path)
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, c_BufferSize, FileOptions.SequentialScan);
        }

        /// <summary>Windows only changes its own copy: it would look right here, but the phone would keep the old content</summary>
        private static IOException CreateOverwriteProblem(string path)
        {
            return new IOException($"Windows does not send changes of existing files to the phone: {path} stays as it is. Copy it with another name, or delete the old file on the phone first.");
        }

        public bool NeedsFinalName(string path) => IsOnPhone(path);

        public Stream CreateDirect(string path, FileSystemEntry source, bool overwrite)
        {
            if (overwrite && IsOnPhone(path))
                throw CreateOverwriteProblem(path);
            FileStream stream = new FileStream(path, overwrite ? FileMode.Truncate : FileMode.CreateNew, FileAccess.Write, FileShare.None, c_BufferSize, FileOptions.SequentialScan);
#if NET7_0_OR_GREATER
            // the file is sent when it is closed
            if (source.LastWriteTimeUtc != default)
                File.SetLastWriteTimeUtc(stream.SafeFileHandle, source.LastWriteTimeUtc);
#endif
            return stream;
        }

        public void SetMetadata(string path, FileSystemEntry source)
        {
            if (source.IsDirectory)
                System.IO.Directory.SetLastWriteTimeUtc(path, source.LastWriteTimeUtc);
            else
                File.SetLastWriteTimeUtc(path, source.LastWriteTimeUtc);
            if (s_IsWindows)
            {
                const FileAttributes copied = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;
                FileAttributes attributes = File.GetAttributes(path) & ~copied | source.Attributes & copied;
                File.SetAttributes(path, attributes);
            }
#if NET7_0_OR_GREATER
            // the source may be in another file system
            else if (!OperatingSystem.IsWindows() && (File.Exists(source.FullPath) || System.IO.Directory.Exists(source.FullPath)))
                File.SetUnixFileMode(path, File.GetUnixFileMode(source.FullPath));
#endif
        }

        public void ClearReadOnly(string path) => File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        #endregion

        private static class NativeMethods
        {
            private const uint c_NameSurrogate = 0x20000000;
            private static readonly IntPtr s_InvalidHandle = new IntPtr(-1);

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct FindData
            {
                public uint Attributes;
                public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
                public uint FileSizeHigh, FileSizeLow;
                public uint ReparseTag, Reserved;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string AlternateFileName;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr FindFirstFileW(string fileName, out FindData data);

            [DllImport("kernel32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool FindClose(IntPtr handle);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetVolumePathNameW(string fileName, StringBuilder volume, uint size);

            public static bool IsNameSurrogate(string path)
            {
                IntPtr handle = FindFirstFileW(ExtendedPath(path), out FindData data);
                // not readable: treat it as a link, so that nothing behind it is ever deleted
                if (handle == s_InvalidHandle)
                    return true;
                FindClose(handle);
                return (data.ReparseTag & c_NameSurrogate) != 0;
            }

            public static string? GetFinalPath(string path)
            {
                const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
                using (SafeFileHandle handle = CreateFileW(ExtendedPath(path), 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero))
                {
                    if (handle.IsInvalid)
                        return null;
                    StringBuilder buffer = new StringBuilder(32768);
                    uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                    if (length == 0 || length >= buffer.Capacity)
                        return null;
                    string result = buffer.ToString();
                    if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                        return @"\\" + result.Substring(8);
                    return result.StartsWith(@"\\?\", StringComparison.Ordinal) ? result.Substring(4) : result;
                }
            }

            /// <summary>drive or folder a volume is mounted at</summary>
            public static string? GetVolumeRoot(string path)
            {
                StringBuilder buffer = new StringBuilder(32768);
                return GetVolumePathNameW(path, buffer, (uint)buffer.Capacity) ? buffer.ToString() : null;
            }

            private static string ExtendedPath(string path)
            {
                if (path.Length < 248 || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                    return path;
                return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
            }
        }
    }
}
