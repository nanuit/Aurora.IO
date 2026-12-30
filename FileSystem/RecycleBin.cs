using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// recycle bin of Windows, trash of the Linux desktops (with "gio" of GLib)
    /// </summary>
    public static class RecycleBin
    {
        private const uint c_Delete = 3;
        private const ushort c_Silent = 0x4, c_NoConfirmation = 0x10, c_AllowUndo = 0x40, c_WantNukeWarning = 0x4000;
        private const int c_Cancelled = 1223;

        public static bool IsSupported => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || FindGio() != null;

        /// <summary>
        /// Moves files and directories to the recycle bin. Windows asks the user before it deletes something permanently
        /// that does not fit into the recycle bin.
        /// </summary>
        /// <returns>false if the user cancelled it</returns>
        public static bool Delete(IEnumerable<string> paths)
        {
            string[] files = paths.Select(Path.GetFullPath).ToArray();
            if (files.Length == 0)
                return true;
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? DeleteWindows(files) : DeleteUnix(files);
        }

        private static bool DeleteWindows(string[] files)
        {
            // list of names, each one ends with a zero and the list with another one
            string from = string.Join("\0", files) + "\0\0";
            const ushort flags = c_AllowUndo | c_NoConfirmation | c_Silent | c_WantNukeWarning;
            IntPtr names = Marshal.StringToHGlobalUni(from);
            int result;
            bool aborted;
            try
            {
                if (IntPtr.Size == 4)
                {
                    FileOperation32 operation = new FileOperation32 { Function = c_Delete, From = names, Flags = flags };
                    result = SHFileOperation32(ref operation);
                    aborted = operation.Aborted != 0;
                }
                else
                {
                    FileOperation64 operation = new FileOperation64 { Function = c_Delete, From = names, Flags = flags };
                    result = SHFileOperation64(ref operation);
                    aborted = operation.Aborted != 0;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(names);
            }
            if (aborted || result == c_Cancelled)
                return false;
            if (result != 0)
                throw new IOException($"Moving to the recycle bin failed (error 0x{result:X})");
            return true;
        }

        private static bool DeleteUnix(string[] files)
        {
#if NET6_0_OR_GREATER
            string gio = FindGio() ?? throw new IOException("No recycle bin: the program gio is not installed");
            foreach (string file in files)
            {
                ProcessStartInfo start = new ProcessStartInfo(gio) { RedirectStandardError = true, UseShellExecute = false };
                start.ArgumentList.Add("trash");
                start.ArgumentList.Add("--");
                start.ArgumentList.Add(file);
                using (Process process = Process.Start(start) ?? throw new IOException("gio could not be started"))
                {
                    string error = process.StandardError.ReadToEnd();
                    process.WaitForExit();
                    if (process.ExitCode != 0)
                        throw new IOException(error.Trim());
                }
            }
            return true;
#else
            throw new PlatformNotSupportedException();
#endif
        }

        private static string? FindGio()
        {
            return new[] { "/usr/bin/gio", "/usr/local/bin/gio", "/bin/gio" }.FirstOrDefault(File.Exists);
        }

        // the structure is only packed in 32 bit processes
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct FileOperation32
        {
            public IntPtr Window;
            public uint Function;
            public IntPtr From;
            public IntPtr To;
            public ushort Flags;
            public int Aborted;
            public IntPtr NameMappings;
            public IntPtr ProgressTitle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileOperation64
        {
            public IntPtr Window;
            public uint Function;
            public IntPtr From;
            public IntPtr To;
            public ushort Flags;
            public int Aborted;
            public IntPtr NameMappings;
            public IntPtr ProgressTitle;
        }

        [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation32(ref FileOperation32 operation);

        [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation64(ref FileOperation64 operation);
    }
}
