using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// Shows ZIP archives of another file system as directories: "C:\Data\photos.zip\2026\a.jpg". The archive itself is still a
    /// file, but its content can be listed. Archives can only be read, <see cref="ZipCreator"/> creates new ones.
    /// </summary>
    public class ZipFileSystem : IFileSystem, ISizedFileSystem, IDirectFileSystem
    {
        #region Private Members
        private const int c_Indexes = 4;
        private const int c_IdleTime = 300;
        private const string c_Zone = ":Zone.Identifier";
        private readonly IFileSystem m_FileSystem;
        private readonly object m_SyncObject = new object();
        // the last archives, the newest one at the end
        private readonly List<ZipIndex> m_Indexes = new List<ZipIndex>();
        // opened archives: reading the table of contents again for each file would be slow
        private readonly List<Reader> m_IdleReaders = new List<Reader>();
        private readonly Timer m_Timer;
        #endregion
        #region To life and die in starlight
        public ZipFileSystem(IFileSystem fileSystem)
        {
            m_FileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            m_Timer = new Timer(_ => CloseIdleReaders());
        }
        #endregion
        #region Archives
        /// <summary>extensions of files that are shown as directories</summary>
        public IReadOnlyCollection<string> Extensions { get; set; } = new[] { ".zip" };

        /// <summary>true if the name has the extension of an archive</summary>
        public bool IsArchiveName(string name) => Extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);

        /// <summary>the archive a directory belongs to, also for the archive itself; null for other directories</summary>
        public string? GetArchive(string directory) => Split(directory)?.Archive.FullPath;

        /// <summary>true for a file or directory in an archive, false for the archive itself</summary>
        public bool IsInArchive(string path) => Split(path) is Location location && location.Path.Length > 0;

        /// <summary>finds the first part of the path that is an archive</summary>
        private Location? Split(string path)
        {
            for (int end = 1; end <= path.Length; end++)
            {
                if (end < path.Length && !IsSeparator(path[end]) || IsSeparator(path[end - 1]))
                    continue;
                string start = path.Substring(0, end);
                if (!IsArchiveName(start))
                    continue;
                FileSystemEntry? entry;
                try
                {
                    entry = m_FileSystem.GetEntry(start);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
                {
                    // the following access reports the problem
                    return null;
                }
                if (entry == null)
                    return null;
                if (!entry.IsDirectory)
                    return new Location(entry, string.Join(Path.DirectorySeparatorChar.ToString(), path.Substring(end).Split(s_Separators, StringSplitOptions.RemoveEmptyEntries)));
            }
            return null;
        }

        private static readonly char[] s_Separators = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

        private static bool IsSeparator(char character) => character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar;

        private ZipIndex GetIndex(FileSystemEntry archive)
        {
            lock (m_SyncObject)
            {
                ZipIndex? known = m_Indexes.Find(i => i.IsCurrent(archive));
                if (known != null)
                {
                    m_Indexes.Remove(known);
                    m_Indexes.Add(known);
                    return known;
                }
            }
            Reader reader = Rent(archive);
            ZipIndex index;
            try
            {
                index = new ZipIndex(archive, reader.Zip, IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            }
            catch (InvalidDataException ex)
            {
                reader.Dispose();
                throw Damaged(archive, ex);
            }
            catch
            {
                reader.Dispose();
                throw;
            }
            Return(reader);
            lock (m_SyncObject)
            {
                m_Indexes.RemoveAll(i => i.Archive.FullPath == archive.FullPath);
                m_Indexes.Add(index);
                if (m_Indexes.Count > c_Indexes)
                    m_Indexes.RemoveAt(0);
            }
            return index;
        }

        private static IOException Damaged(FileSystemEntry archive, Exception ex) => new IOException($"{archive.FullPath} is damaged or no ZIP archive: {ex.Message}", ex);

        private Reader Rent(FileSystemEntry archive)
        {
            lock (m_SyncObject)
            {
                Reader? idle = m_IdleReaders.Find(r => ZipIndex.IsSame(r.Archive, archive));
                if (idle != null)
                {
                    m_IdleReaders.Remove(idle);
                    return idle;
                }
            }
            Stream stream = m_FileSystem.OpenRead(archive.FullPath);
            try
            {
                return new Reader(archive, new ZipArchive(stream, ZipArchiveMode.Read, false, new ZipNameEncoding()));
            }
            catch (InvalidDataException ex)
            {
                stream.Dispose();
                throw Damaged(archive, ex);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private void Return(Reader reader)
        {
            lock (m_SyncObject)
                m_IdleReaders.Add(reader);
            m_Timer.Change(c_IdleTime, Timeout.Infinite);
        }

        /// <summary>an archive that is not used any more must not stay open</summary>
        private void CloseIdleReaders()
        {
            List<Reader> readers;
            lock (m_SyncObject)
            {
                readers = m_IdleReaders.ToList();
                m_IdleReaders.Clear();
            }
            foreach (Reader reader in readers)
            {
                try
                {
                    reader.Dispose();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ObjectDisposedException)
                {
                    // The connection to the archive is gone, it was only read. An exception in the timer would end the program.
                }
            }
        }

        private static ZipIndex.Node FindDirectory(ZipIndex index, Location location)
        {
            ZipIndex.Node? node = index.Find(location.Path);
            return node != null && node.IsDirectory ? node : throw new DirectoryNotFoundException($"{location} does not exist");
        }

        private void CheckWritable(string path)
        {
            if (IsInArchive(path))
                throw new NotSupportedException($"{path}: archives can only be read");
        }
        #endregion
        #region Query
        public bool IsCaseSensitive => m_FileSystem.IsCaseSensitive;

        public IReadOnlyList<FileSystemRoot> GetRoots() => m_FileSystem.GetRoots();

        public IReadOnlyList<FileSystemEntry> List(string path, CancellationToken token = default)
        {
            return Split(path) is Location location ? FindDirectory(GetIndex(location.Archive), location).List() : m_FileSystem.List(path, token);
        }

        public FileSystemEntry? GetEntry(string path)
        {
            if (!(Split(path) is Location location))
                return m_FileSystem.GetEntry(path);
            return location.Path.Length == 0 ? location.Archive : GetIndex(location.Archive).Find(location.Path)?.Entry;
        }

        public string? GetParent(string path) => m_FileSystem.GetParent(path);
        public string GetName(string path) => m_FileSystem.GetName(path);
        public string Combine(string directory, string name) => m_FileSystem.Combine(directory, name);

        public string GetRealPath(string path)
        {
            if (!(Split(path) is Location location))
                return m_FileSystem.GetRealPath(path);
            string archive = m_FileSystem.GetRealPath(location.Archive.FullPath);
            return location.Path.Length == 0 ? archive : archive + Path.DirectorySeparatorChar + location.Path;
        }

        public bool IsSameVolume(string directory1, string directory2)
        {
            return Split(directory1) == null && Split(directory2) == null && m_FileSystem.IsSameVolume(directory1, directory2);
        }

        /// <summary>the stream of a file in an archive can only be read from the beginning to the end</summary>
        public Stream OpenRead(string path)
        {
            if (!(Split(path) is Location location) || location.Path.Length == 0)
                return m_FileSystem.OpenRead(path);
            ZipIndex.Node node = GetIndex(location.Archive).Find(location.Path) ?? throw new FileNotFoundException($"{path} does not exist");
            if (node.IsDirectory)
                throw new UnauthorizedAccessException($"{path} is a directory");
            Reader reader = Rent(location.Archive);
            try
            {
                ZipArchiveEntry? entry = node.Number < reader.Zip.Entries.Count ? reader.Zip.Entries[node.Number] : null;
                if (entry == null || entry.FullName != node.RawName || entry.Length != node.Length)
                    throw new IOException($"{location.Archive.FullPath} was changed");
#if NET8_0_OR_GREATER
                if (entry.IsEncrypted)
                    throw new IOException($"{path} is encrypted, this is not supported");
#endif
                return new ZipEntryStream(entry.Open(), node.Entry, node.Crc, usable =>
                                                                              {
                                                                                  if (usable)
                                                                                      Return(reader);
                                                                                  else
                                                                                      reader.Dispose();
                                                                              });
            }
            catch (InvalidDataException ex)
            {
                reader.Dispose();
                throw new IOException($"{path} cannot be read: {ex.Message}", ex);
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }
        #endregion
        #region Change
        public void CreateDirectory(string path)
        {
            if (Split(path) != null)
                throw new NotSupportedException($"{path}: archives can only be read");
            m_FileSystem.CreateDirectory(path);
        }

        public void CopyDirectoryLink(string source, string target)
        {
            CheckWritable(target);
            m_FileSystem.CopyDirectoryLink(source, target);
        }

        public void DeleteFile(string path)
        {
            CheckWritable(path);
            if (IsArchiveName(path))
                CloseIdleReaders();
            m_FileSystem.DeleteFile(path);
        }

        public void DeleteDirectory(string path)
        {
            CheckWritable(path);
            m_FileSystem.DeleteDirectory(path);
        }

        public void Move(FileSystemEntry source, string target, bool overwrite)
        {
            CheckWritable(source.FullPath);
            CheckWritable(target);
            // An open archive could not be replaced, a directory can contain one. Not for other files: while they are copied out of
            // an archive, it would be opened again for each of them.
            if (source.IsDirectory || IsArchiveName(source.FullPath) || IsArchiveName(target))
                CloseIdleReaders();
            m_FileSystem.Move(source, target, overwrite);
        }

        public Stream CreateFile(string path)
        {
            CheckWritable(path);
            return m_FileSystem.CreateFile(path);
        }

        public bool NeedsFinalName(string path) => m_FileSystem is IDirectFileSystem direct && direct.NeedsFinalName(path);

        public Stream CreateDirect(string path, FileSystemEntry source, bool overwrite)
        {
            CheckWritable(path);
            if (IsArchiveName(path))
                CloseIdleReaders();
            return ((IDirectFileSystem)m_FileSystem).CreateDirect(path, source, overwrite);
        }

        public Stream CreateFile(string path, long length)
        {
            CheckWritable(path);
            return m_FileSystem is ISizedFileSystem sized ? sized.CreateFile(path, length) : m_FileSystem.CreateFile(path);
        }

        public void SetMetadata(string path, FileSystemEntry source)
        {
            CheckWritable(path);
            // first: it changes the time, and a read only file could not be changed any more
            if (!source.IsDirectory && Split(source.FullPath) is Location location && location.Path.Length > 0)
                CopyZone(location.Archive.FullPath, path);
            m_FileSystem.SetMetadata(path, source);
        }

        /// <summary>
        /// Files of an archive from the internet are from the internet too: Windows warns before they are executed.
        /// </summary>
        private static void CopyZone(string archive, string path)
        {
#if NET6_0_OR_GREATER
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            try
            {
                if (File.Exists(archive + c_Zone))
                    File.WriteAllText(path + c_Zone, File.ReadAllText(archive + c_Zone));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                // the drive has no alternate data streams
            }
#endif
        }

        public void ClearReadOnly(string path)
        {
            CheckWritable(path);
            m_FileSystem.ClearReadOnly(path);
        }
        #endregion

        private sealed class Location
        {
            public Location(FileSystemEntry archive, string path)
            {
                Archive = archive;
                Path = path;
            }

            public FileSystemEntry Archive { get; }
            /// <summary>path in the archive, empty for the archive itself</summary>
            public string Path { get; }

            public override string ToString() => Path.Length == 0 ? Archive.FullPath : Archive.FullPath + System.IO.Path.DirectorySeparatorChar + Path;
        }

        /// <summary>an opened archive, used by one stream at a time</summary>
        private sealed class Reader : IDisposable
        {
            public Reader(FileSystemEntry archive, ZipArchive zip)
            {
                Archive = archive;
                Zip = zip;
            }

            public FileSystemEntry Archive { get; }
            public ZipArchive Zip { get; }

            public void Dispose() => Zip.Dispose();
        }
    }
}
