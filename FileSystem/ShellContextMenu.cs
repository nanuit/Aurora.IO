using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

// the class can only be created on Windows (IsSupported)
#pragma warning disable CA1416

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// The context menu of the Windows Explorer for files or for the background of a directory, including the commands of
    /// other programs. It has to be used in one STA thread, usually the one of the user interface.
    /// </summary>
    public sealed class ShellContextMenu : IDisposable
    {
        #region Private Members
        private const uint c_FirstCommand = 1;
        private const uint c_LastCommand = 0x7FFF;
        private static readonly IntPtr s_SubclassId = new IntPtr(0x41555243);

        private readonly string m_Directory;
        private IContextMenu? m_Menu;
        private IntPtr m_Handle;
        #endregion
        #region To life and die in starlight
        private ShellContextMenu(string directory, IContextMenu menu, bool extended)
        {
            m_Directory = directory;
            m_Menu = menu;
            m_Handle = CreatePopupMenu();
            const uint canRename = 0x10, extendedVerbs = 0x100;
            int result = menu.QueryContextMenu(m_Handle, 0, c_FirstCommand, c_LastCommand, canRename | (extended ? extendedVerbs : 0));
            if (result < 0)
            {
                Dispose();
                Marshal.ThrowExceptionForHR(result);
            }
        }

        public static bool IsSupported => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        /// <summary>menu for files and directories, all of them have to be in the same directory</summary>
        /// <param name="extended">also the commands the Explorer only shows with the shift key</param>
        public static ShellContextMenu ForFiles(IReadOnlyList<string> paths, bool extended = false)
        {
            if (paths.Count == 0)
                throw new ArgumentException("no files", nameof(paths));
            string directory = System.IO.Path.GetDirectoryName(paths[0]) ?? throw new ArgumentException($"{paths[0]} has no directory", nameof(paths));
            if (paths.Any(p => !string.Equals(System.IO.Path.GetDirectoryName(p), directory, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("the files are in different directories", nameof(paths));
            List<IntPtr> ids = new List<IntPtr>();
            IShellFolder? folder = null;
            try
            {
                foreach (string path in paths)
                    ids.Add(Parse(path));
                folder = BindToFolder(directory);
                Guid type = typeof(IContextMenu).GUID;
                // the last part of an absolute id is the id inside its folder
                IntPtr[] children = ids.Select(ILFindLastID).ToArray();
                Check(folder.GetUIObjectOf(IntPtr.Zero, (uint)children.Length, children, ref type, IntPtr.Zero, out object menu), directory);
                return new ShellContextMenu(directory, (IContextMenu)menu, extended);
            }
            finally
            {
                foreach (IntPtr id in ids)
                    Marshal.FreeCoTaskMem(id);
                if (folder != null)
                    Marshal.ReleaseComObject(folder);
            }
        }

        /// <summary>menu for the free space of a directory: paste, new, ...</summary>
        public static ShellContextMenu ForDirectory(string directory, bool extended = false)
        {
            IShellFolder folder = BindToFolder(directory);
            try
            {
                Guid type = typeof(IContextMenu).GUID;
                Check(folder.CreateViewObject(IntPtr.Zero, ref type, out object menu), directory);
                return new ShellContextMenu(directory, (IContextMenu)menu, extended);
            }
            finally
            {
                Marshal.ReleaseComObject(folder);
            }
        }

        /// <summary>
        /// Shows all menus of Windows in this process dark or light. Windows has no documented function for it, menus stay
        /// light if the version does not have it (before Windows 10 1903).
        /// </summary>
        /// <returns>false if it is not possible</returns>
        public static bool SetDarkMode(bool isDark)
        {
            const int firstBuild = 18362, forceDark = 2, forceLight = 3;
            if (!IsSupported || Environment.OSVersion.Version.Build < firstBuild)
                return false;
            try
            {
                SetPreferredAppMode(isDark ? forceDark : forceLight);
                FlushMenuThemes();
                return true;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (m_Handle != IntPtr.Zero)
                DestroyMenu(m_Handle);
            m_Handle = IntPtr.Zero;
            if (m_Menu != null)
                Marshal.ReleaseComObject(m_Menu);
            m_Menu = null;
        }
        #endregion
        #region Public Methods
        /// <summary>language independent names of the commands, e.g. "copy" or "properties"; not all commands have one</summary>
        public IReadOnlyList<string> GetVerbs()
        {
            List<string> verbs = new List<string>();
            int count = GetMenuItemCount(m_Handle);
            for (int i = 0; i < count; i++)
            {
                uint id = GetMenuItemID(m_Handle, i);
                if (id >= c_FirstCommand && id <= c_LastCommand && GetVerb(id) is { Length: > 0 } verb)
                    verbs.Add(verb);
            }
            return verbs;
        }

        /// <summary>
        /// Shows the menu and executes the chosen command. Returns when the menu is closed.
        /// </summary>
        /// <param name="owner">handle of a window of this thread</param>
        /// <param name="x">position on the screen in pixels</param>
        /// <param name="y">position on the screen in pixels</param>
        /// <returns>
        /// the name of the command, null if there was none. "rename" is not executed: the name has to be edited by the caller.
        /// </returns>
        public string? Show(IntPtr owner, int x, int y)
        {
            const uint returnCommand = 0x100, rightButton = 0x2;
            if (m_Menu == null)
                throw new ObjectDisposedException(nameof(ShellContextMenu));
            // submenus like "Send to" are filled and drawn by the shell: it gets the messages of the menu
            SubclassProcedure procedure = OnMessage;
            bool isSubclassed = SetWindowSubclass(owner, procedure, s_SubclassId, IntPtr.Zero);
            uint command;
            try
            {
                command = TrackPopupMenuEx(m_Handle, returnCommand | rightButton, x, y, owner, IntPtr.Zero);
            }
            finally
            {
                if (isSubclassed)
                    RemoveWindowSubclass(owner, procedure, s_SubclassId);
                GC.KeepAlive(procedure);
            }
            if (command < c_FirstCommand)
                return null;
            string verb = GetVerb(command) ?? string.Empty;
            if (!string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase))
                Invoke(owner, command, x, y);
            return verb.ToLowerInvariant();
        }
        #endregion
        #region Private Methods
        private void Invoke(IntPtr owner, uint command, int x, int y)
        {
            const uint unicode = 0x4000, usePosition = 0x20000000;
            const int cancelled = unchecked((int)0x800704C7), aborted = unchecked((int)0x80004004);
            IntPtr verb = new IntPtr(command - c_FirstCommand);
            InvokeCommandInfo info = new InvokeCommandInfo
                                     {
                                         Size = Marshal.SizeOf(typeof(InvokeCommandInfo)), Mask = unicode | usePosition, Window = owner,
                                         Verb = verb, VerbW = verb, Directory = m_Directory, DirectoryW = m_Directory, Show = 1, X = x, Y = y
                                     };
            int result = m_Menu!.InvokeCommand(ref info);
            if (result < 0 && result != cancelled && result != aborted)
                throw new IOException(Marshal.GetExceptionForHR(result)?.Message ?? $"The command failed (error 0x{result:X})");
        }

        private string? GetVerb(uint command)
        {
            const uint verbW = 4;
            const int length = 260;
            IntPtr buffer = Marshal.AllocHGlobal(length * 2);
            try
            {
                Marshal.WriteInt16(buffer, 0);
                return m_Menu!.GetCommandString(new IntPtr(command - c_FirstCommand), verbW, IntPtr.Zero, buffer, length) == 0 ? Marshal.PtrToStringUni(buffer) : null;
            }
            catch (Exception ex) when (ex is COMException || ex is NotImplementedException || ex is ArgumentException)
            {
                // some programs do not implement it
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private IntPtr OnMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data)
        {
            const uint drawItem = 0x2B, measureItem = 0x2C, initMenuPopup = 0x117, menuChar = 0x120;
            bool isMenuMessage = message == initMenuPopup || message == menuChar || (message == drawItem || message == measureItem) && wParam == IntPtr.Zero;
            if (isMenuMessage)
            {
                // an exception must not get into the message loop of Windows
                try
                {
                    if (m_Menu is IContextMenu3 menu3)
                    {
                        if (menu3.HandleMenuMsg2(message, wParam, lParam, out IntPtr result) == 0)
                            return result;
                    }
                    else if (message != menuChar && m_Menu is IContextMenu2 menu2 && menu2.HandleMenuMsg(message, wParam, lParam) == 0)
                        return message == initMenuPopup ? IntPtr.Zero : new IntPtr(1);
                }
                catch (Exception)
                {
                    // the default behavior of the window is used
                }
            }
            return DefSubclassProc(window, message, wParam, lParam);
        }

        private static IntPtr Parse(string path)
        {
            Check(SHParseDisplayName(path, IntPtr.Zero, out IntPtr id, 0, IntPtr.Zero), path);
            return id;
        }

        private static IShellFolder BindToFolder(string directory)
        {
            IntPtr id = Parse(directory);
            try
            {
                Guid type = typeof(IShellFolder).GUID;
                Check(SHBindToObject(IntPtr.Zero, id, IntPtr.Zero, ref type, out object folder), directory);
                return (IShellFolder)folder;
            }
            finally
            {
                Marshal.FreeCoTaskMem(id);
            }
        }

        private static void Check(int result, string path)
        {
            if (result < 0)
                throw new IOException($"{path}: {Marshal.GetExceptionForHR(result)?.Message}");
        }
        #endregion
        #region Windows
        private delegate IntPtr SubclassProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct InvokeCommandInfo
        {
            public int Size;
            public uint Mask;
            public IntPtr Window;
            public IntPtr Verb;
            [MarshalAs(UnmanagedType.LPStr)] public string? Parameters;
            [MarshalAs(UnmanagedType.LPStr)] public string? Directory;
            public int Show;
            public uint HotKey;
            public IntPtr Icon;
            [MarshalAs(UnmanagedType.LPStr)] public string? Title;
            public IntPtr VerbW;
            [MarshalAs(UnmanagedType.LPWStr)] public string? ParametersW;
            [MarshalAs(UnmanagedType.LPWStr)] public string? DirectoryW;
            [MarshalAs(UnmanagedType.LPWStr)] public string? TitleW;
            public int X;
            public int Y;
        }

        // the methods have to be in the order of the COM interfaces, also the ones that are not used
        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellFolder
        {
            [PreserveSig] int ParseDisplayName(IntPtr window, IntPtr context, IntPtr name, IntPtr eaten, out IntPtr id, IntPtr attributes);
            [PreserveSig] int EnumObjects(IntPtr window, uint flags, out IntPtr list);
            [PreserveSig] int BindToObject(IntPtr id, IntPtr context, ref Guid type, out IntPtr result);
            [PreserveSig] int BindToStorage(IntPtr id, IntPtr context, ref Guid type, out IntPtr result);
            [PreserveSig] int CompareIDs(IntPtr parameter, IntPtr id1, IntPtr id2);
            [PreserveSig] int CreateViewObject(IntPtr window, ref Guid type, [MarshalAs(UnmanagedType.Interface)] out object result);
            [PreserveSig] int GetAttributesOf(uint count, IntPtr ids, IntPtr attributes);
            [PreserveSig] int GetUIObjectOf(IntPtr window, uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] ids, ref Guid type, IntPtr reserved, [MarshalAs(UnmanagedType.Interface)] out object result);
            [PreserveSig] int GetDisplayNameOf(IntPtr id, uint flags, IntPtr name);
            [PreserveSig] int SetNameOf(IntPtr window, IntPtr id, IntPtr name, uint flags, out IntPtr newId);
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref InvokeCommandInfo info);
            [PreserveSig] int GetCommandString(IntPtr command, uint type, IntPtr reserved, IntPtr name, uint length);
        }

        [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu2
        {
            [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref InvokeCommandInfo info);
            [PreserveSig] int GetCommandString(IntPtr command, uint type, IntPtr reserved, IntPtr name, uint length);
            [PreserveSig] int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
        }

        [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu3
        {
            [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
            [PreserveSig] int InvokeCommand(ref InvokeCommandInfo info);
            [PreserveSig] int GetCommandString(IntPtr command, uint type, IntPtr reserved, IntPtr name, uint length);
            [PreserveSig] int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
            [PreserveSig] int HandleMenuMsg2(uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr id, uint attributesIn, IntPtr attributesOut);

        [DllImport("shell32.dll")]
        private static extern int SHBindToObject(IntPtr folder, IntPtr id, IntPtr context, ref Guid type, [MarshalAs(UnmanagedType.Interface)] out object result);

        [DllImport("shell32.dll")]
        private static extern IntPtr ILFindLastID(IntPtr id);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr menu);

        [DllImport("user32.dll")]
        private static extern int GetMenuItemCount(IntPtr menu);

        [DllImport("user32.dll")]
        private static extern uint GetMenuItemID(IntPtr menu, int position);

        [DllImport("user32.dll")]
        private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

        [DllImport("uxtheme.dll", EntryPoint = "#135")]
        private static extern int SetPreferredAppMode(int mode);

        [DllImport("uxtheme.dll", EntryPoint = "#136")]
        private static extern void FlushMenuThemes();

        [DllImport("comctl32.dll")]
        private static extern bool SetWindowSubclass(IntPtr window, SubclassProcedure procedure, IntPtr id, IntPtr data);

        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(IntPtr window, SubclassProcedure procedure, IntPtr id);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        #endregion
    }
}
