using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

// the Windows part is only used there
#pragma warning disable CA1416

namespace Aurora.IO.FileSystem
{
    public class RecycleResult
    {
        /// <summary>
        /// Files that would have been deleted permanently, e.g. on network drives. They still exist, the user has to decide.
        /// </summary>
        public List<string> NotRecyclable { get; } = new List<string>();
        /// <summary>files that could not be deleted with the reason</summary>
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// recycle bin of Windows, trash of the Linux desktops (with "gio" of GLib)
    /// </summary>
    public static class RecycleBin
    {
        public static bool IsSupported => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || FindGio() != null;

        /// <summary>
        /// Moves files and directories to the recycle bin. Nothing is ever deleted permanently: what does not get into the
        /// recycle bin stays where it is and is part of the result.
        /// </summary>
        public static RecycleResult Delete(IEnumerable<string> paths)
        {
            List<string> files = paths.Select(Path.GetFullPath).ToList();
            RecycleResult result = new RecycleResult();
            if (files.Count == 0)
                return result;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                DeleteUnix(files, result);
                return result;
            }
            // the interface of Windows needs a STA thread
            Exception? error = null;
            Thread thread = new Thread(() =>
                                       {
                                           try
                                           {
                                               DeleteWindows(files, result);
                                           }
                                           catch (Exception ex)
                                           {
                                               error = ex;
                                           }
                                       }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null)
                throw new IOException(error.Message, error);
            return result;
        }

        private static bool Exists(string path) => File.Exists(path) || System.IO.Directory.Exists(path);

        #region Windows
        private static void DeleteWindows(List<string> files, RecycleResult result)
        {
            // everything at once is much faster
            if (files.Count > 1)
            {
                Execute(files);
                files = files.Where(Exists).ToList();
            }
            // Windows stops at the first file that cannot be recycled: decide for each of the remaining files
            HashSet<string> networkRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                string root = Path.GetPathRoot(file) ?? string.Empty;
                if (networkRoots.Contains(root))
                {
                    result.NotRecyclable.Add(file);
                    continue;
                }
                DeleteSink sink = Execute(new[] { file });
                if (sink.IsPermanent)
                {
                    result.NotRecyclable.Add(file);
                    if (IsNetwork(root))
                        networkRoots.Add(root);
                }
                else if (Exists(file))
                    result.Errors.Add($"{file}: {GetMessage(sink.Error)}");
            }
        }

        private static bool IsNetwork(string root)
        {
            return root.StartsWith(@"\\", StringComparison.Ordinal) && !root.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                   root.Length > 1 && root[1] == ':' && new DriveInfo(root).DriveType == DriveType.Network;
        }

        private static DeleteSink Execute(IEnumerable<string> files)
        {
            const uint silent = 0x4, noConfirmation = 0x10, allowUndo = 0x40, noErrorDialog = 0x400, recycleOnDelete = 0x80000;
            DeleteSink sink = new DeleteSink();
            IFileOperation operation = (IFileOperation)new FileOperationClass();
            List<object> items = new List<object>();
            try
            {
                Marshal.ThrowExceptionForHR(operation.SetOperationFlags(silent | noConfirmation | allowUndo | noErrorDialog | recycleOnDelete));
                // without the sink files could be deleted permanently
                Marshal.ThrowExceptionForHR(operation.Advise(sink, out uint cookie));
                Guid type = typeof(IShellItem).GUID;
                foreach (string file in files)
                {
                    int found = SHCreateItemFromParsingName(file, IntPtr.Zero, ref type, out object item);
                    if (found < 0)
                    {
                        sink.Error = found;
                        continue;
                    }
                    items.Add(item);
                    Marshal.ThrowExceptionForHR(operation.DeleteItem((IShellItem)item, null));
                }
                if (items.Count > 0)
                {
                    int result = operation.PerformOperations();
                    if (result < 0 && sink.Error >= 0)
                        sink.Error = result;
                }
                operation.Unadvise(cookie);
            }
            finally
            {
                foreach (object item in items)
                    Marshal.ReleaseComObject(item);
                Marshal.ReleaseComObject(operation);
            }
            return sink;
        }

        private static string GetMessage(int error)
        {
            // numbers of the shell without a message
            switch (error)
            {
                case 0:
                    return "it could not be moved to the recycle bin";
                case unchecked((int)0x80270002):
                    return "administrator rights are needed";
                case unchecked((int)0x80270021):
                case unchecked((int)0x80270022):
                    return "access is denied";
                case unchecked((int)0x80270023):
                case unchecked((int)0x80270024):
                    return "the path was not found";
                case unchecked((int)0x80270027):
                case unchecked((int)0x80270028):
                    return "the file is used by another program";
                default:
                    return Marshal.GetExceptionForHR(error)?.Message ?? $"error 0x{error:X}";
            }
        }

        /// <summary>gets the decision of Windows before anything is deleted</summary>
        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class DeleteSink : IFileOperationProgressSink
        {
            private const uint c_Recycle = 0x80;
            private const int c_Abort = unchecked((int)0x80004004);

            /// <summary>Windows wanted to delete a file permanently, this was prevented</summary>
            public bool IsPermanent { get; private set; }
            public int Error { get; set; }

            public int PreDeleteItem(uint flags, IntPtr item)
            {
                if ((flags & c_Recycle) != 0)
                    return 0;
                IsPermanent = true;
                return c_Abort;
            }

            public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycled)
            {
                if (result < 0 && !IsPermanent)
                    Error = result;
                return 0;
            }

            public int StartOperations() => 0;
            public int FinishOperations(int result) => 0;
            public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => 0;
            public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) => 0;
            public int PreMoveItem(uint flags, IntPtr item, IntPtr directory, IntPtr name) => 0;
            public int PostMoveItem(uint flags, IntPtr item, IntPtr directory, IntPtr name, int result, IntPtr created) => 0;
            public int PreCopyItem(uint flags, IntPtr item, IntPtr directory, IntPtr name) => 0;
            public int PostCopyItem(uint flags, IntPtr item, IntPtr directory, IntPtr name, int result, IntPtr created) => 0;
            public int PreNewItem(uint flags, IntPtr directory, IntPtr name) => 0;
            public int PostNewItem(uint flags, IntPtr directory, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created) => 0;
            public int UpdateProgress(uint total, uint done) => 0;
            public int ResetTimer() => 0;
            public int PauseTimer() => 0;
            public int ResumeTimer() => 0;
        }

        // the methods have to be in the order of the COM interfaces, also the ones that are not used
        [ComImport, Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperationProgressSink
        {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations(int result);
            [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
            [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
            [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr directory, IntPtr name);
            [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr directory, IntPtr name, int result, IntPtr created);
            [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr directory, IntPtr name);
            [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr directory, IntPtr name, int result, IntPtr created);
            [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
            [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr recycled);
            [PreserveSig] int PreNewItem(uint flags, IntPtr directory, IntPtr name);
            [PreserveSig] int PostNewItem(uint flags, IntPtr directory, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created);
            [PreserveSig] int UpdateProgress(uint total, uint done);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
        }

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
            [PreserveSig] int Unadvise(uint cookie);
            [PreserveSig] int SetOperationFlags(uint flags);
            [PreserveSig] int SetProgressMessage(IntPtr message);
            [PreserveSig] int SetProgressDialog(IntPtr dialog);
            [PreserveSig] int SetProperties(IntPtr properties);
            [PreserveSig] int SetOwnerWindow(IntPtr window);
            [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
            [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
            [PreserveSig] int RenameItem(IntPtr item, IntPtr name, IntPtr sink);
            [PreserveSig] int RenameItems(IntPtr items, IntPtr name);
            [PreserveSig] int MoveItem(IntPtr item, IntPtr directory, IntPtr name, IntPtr sink);
            [PreserveSig] int MoveItems(IntPtr items, IntPtr directory);
            [PreserveSig] int CopyItem(IntPtr item, IntPtr directory, IntPtr name, IntPtr sink);
            [PreserveSig] int CopyItems(IntPtr items, IntPtr directory);
            [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
            [PreserveSig] int DeleteItems(IntPtr items);
            [PreserveSig] int NewItem(IntPtr directory, uint attributes, IntPtr name, IntPtr template, IntPtr sink);
            [PreserveSig] int PerformOperations();
            [PreserveSig] int GetAnyOperationsAborted(out int aborted);
        }

        [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
        private class FileOperationClass
        {
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid type, [MarshalAs(UnmanagedType.Interface)] out object item);
        #endregion
        #region Unix
        private static void DeleteUnix(List<string> files, RecycleResult result)
        {
#if NET6_0_OR_GREATER
            string gio = FindGio() ?? throw new IOException("No recycle bin: the program gio is not installed");
            // several files at once are much faster
            for (int start = 0; start < files.Count; start += c_UnixFiles)
            {
                List<string> part = files.GetRange(start, System.Math.Min(c_UnixFiles, files.Count - start));
                HashSet<string> existing = new HashSet<string>(part.Where(ExistsUnix));
                if (existing.Count > 1)
                    ExecuteGio(gio, existing);
                // decide for each of the remaining files, also the ones that never existed
                foreach (string file in part)
                {
                    if (existing.Count > 1 && existing.Contains(file) && !ExistsUnix(file))
                        continue;
                    string? error = ExecuteGio(gio, new[] { file });
                    if (error == null)
                        continue;
                    // gio never deletes permanently: "Trashing on system internal mounts is not supported", "Unable to find or
                    // create trash directory"
                    if (error.IndexOf("not supported", StringComparison.OrdinalIgnoreCase) >= 0 || error.IndexOf("trash directory", StringComparison.OrdinalIgnoreCase) >= 0)
                        result.NotRecyclable.Add(file);
                    else
                        result.Errors.Add(error);
                }
            }
#else
            throw new PlatformNotSupportedException();
#endif
        }

#if NET6_0_OR_GREATER
        private const int c_UnixFiles = 200;

        /// <returns>the message of an error, null if everything was moved</returns>
        private static string? ExecuteGio(string gio, IEnumerable<string> files)
        {
            ProcessStartInfo start = new ProcessStartInfo(gio) { RedirectStandardError = true, UseShellExecute = false };
            // the kind of an error is only recognizable by its text
            start.Environment["LC_ALL"] = "C.UTF-8";
            start.Environment.Remove("LANGUAGE");
            // only local files: no services in the background
            start.Environment["GIO_USE_VFS"] = "local";
            start.ArgumentList.Add("trash");
            start.ArgumentList.Add("--");
            foreach (string file in files)
                start.ArgumentList.Add(file);
            using (Process process = Process.Start(start) ?? throw new IOException("gio could not be started"))
            {
                string error = process.StandardError.ReadToEnd().Trim();
                process.WaitForExit();
                return process.ExitCode == 0 ? null : error.Length > 0 ? error : "gio reported an error without a reason";
            }
        }

        /// <summary>also true for links without a target</summary>
        private static bool ExistsUnix(string path) => Exists(path) || new FileInfo(path).LinkTarget != null;
#endif

        private static string? FindGio()
        {
            return new[] { "/usr/bin/gio", "/usr/local/bin/gio", "/bin/gio" }.FirstOrDefault(File.Exists);
        }
        #endregion
    }
}
