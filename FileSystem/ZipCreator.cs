using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// Packs files and directories into a new ZIP archive. It is written under a temporary name first: a cancelled or failed
    /// operation leaves no incomplete archive and does not damage an existing one.
    /// </summary>
    public class ZipCreator : IFileOperation
    {
        #region Private Members
        private const int c_BufferSize = 1024 * 1024;
        private const int c_ProgressInterval = 100;
        private static readonly DateTime s_FirstTime = new DateTime(1980, 1, 1);
        private static readonly DateTime s_LastTime = new DateTime(2107, 12, 31);
        private readonly IFileSystem m_Source;
        private readonly IFileSystem m_Target;
        private readonly IReadOnlyList<string> m_Paths;
        private readonly ManualResetEventSlim m_Running = new ManualResetEventSlim(true);
        private readonly Stopwatch m_ProgressTimer = new Stopwatch();
        private FileOperationProgress m_Progress = new FileOperationProgress();
        private FileOperationResult m_Result = new FileOperationResult();
        private bool m_SkipErrors;
        private CancellationToken m_Token;
        #endregion
        #region To life and die in starlight
        /// <param name="source">file system of the files</param>
        /// <param name="paths">files and directories with different names</param>
        /// <param name="target">file system of the archive</param>
        /// <param name="archive">full name of the new archive</param>
        public ZipCreator(IFileSystem source, IEnumerable<string> paths, IFileSystem target, string archive)
        {
            m_Source = source ?? throw new ArgumentNullException(nameof(source));
            m_Target = target ?? throw new ArgumentNullException(nameof(target));
            m_Paths = paths.ToArray();
            Archive = archive;
        }
        #endregion
        #region Properties
        public string Archive { get; }
        /// <summary>replaces an existing archive, otherwise it is an error</summary>
        public bool Overwrite { get; set; }
        public CompressionLevel Level { get; set; } = CompressionLevel.Optimal;
        /// <summary>only asked for files that cannot be read: Retry, Skip or Cancel</summary>
        public Func<FileQuestion, FileAnswer>? Ask { get; set; }
        public Action<FileOperationProgress>? ProgressChanged { get; set; }
        public bool IsPaused => !m_Running.IsSet;
        #endregion
        #region Public Methods
        public void Pause() => m_Running.Reset();
        public void Resume() => m_Running.Set();

        public FileOperationResult Run(CancellationToken token = default)
        {
            m_Token = token;
            m_Result = new FileOperationResult();
            m_Progress = new FileOperationProgress();
            m_SkipErrors = false;
            m_ProgressTimer.Restart();
            try
            {
                CheckTarget();
                List<Item> items = Collect();
                Write(items);
                m_Result.FilesDone = m_Progress.FilesDone;
                ReportProgress(true);
            }
            catch (OperationCanceledException)
            {
                m_Result.Cancelled = true;
            }
            // closing an incomplete archive can fail in other ways
            catch (Exception) when (token.IsCancellationRequested)
            {
                m_Result.Cancelled = true;
            }
            catch (Exception ex) when (FileOperation.IsFileError(ex) || ex is InvalidOperationException || ex is InvalidDataException)
            {
                m_Result.Errors.Add($"{Archive} was not created: {ex.Message}");
            }
            return m_Result;
        }
        #endregion
        #region Preparation
        private void CheckTarget()
        {
            FileSystemEntry? existing = m_Target.GetEntry(Archive);
            if (existing != null && (existing.IsDirectory || !Overwrite))
                throw new IOException(existing.IsDirectory ? "a directory has this name" : "it already exists");
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in m_Paths)
            {
                if (!names.Add(m_Source.GetName(path)))
                    throw new IOException($"{m_Source.GetName(path)} is contained twice");
            }
        }

        private List<Item> Collect()
        {
            List<Item> items = new List<Item>();
            foreach (string path in m_Paths)
            {
                FileSystemEntry? entry = null;
                if (Try(path, () => entry = m_Source.GetEntry(path) ?? throw new FileNotFoundException($"{path} does not exist")))
                    Collect(entry!, m_Source.GetName(path), items);
            }
            return items;
        }

        private void Collect(FileSystemEntry entry, string name, List<Item> items)
        {
            CheckPoint();
            if (!entry.IsDirectory)
            {
                // the archive that is replaced can be in one of the directories
                if (string.Equals(entry.Name, m_Target.GetName(Archive), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(m_Source.GetRealPath(entry.FullPath), m_Target.GetRealPath(Archive), StringComparison.OrdinalIgnoreCase))
                    return;
                items.Add(new Item(entry, name));
                m_Progress.FilesTotal++;
                m_Progress.BytesTotal += entry.Length;
                return;
            }
            if (entry.IsLink)
            {
                m_Result.Skipped++;
                m_Result.Errors.Add($"The directory link {entry.FullPath} was not packed");
                return;
            }
            IReadOnlyList<FileSystemEntry> children = Array.Empty<FileSystemEntry>();
            if (!Try(entry.FullPath, () => children = m_Source.List(entry.FullPath, m_Token)))
                return;
            items.Add(new Item(entry, name + "/"));
            foreach (FileSystemEntry child in children)
                Collect(child, name + "/" + child.Name, items);
        }
        #endregion
        #region Writing
        private void Write(List<Item> items)
        {
            string directory = m_Target.GetParent(Archive) ?? throw new IOException("the name is missing");
            m_Target.CreateDirectory(directory);
            string temporary = m_Target.Combine(directory, $"~{Guid.NewGuid():N}.part");
            bool created = false;
            bool finished = false;
            try
            {
                using (Stream output = m_Target.CreateFile(temporary))
                {
                    created = true;
                    using (ZipArchive zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                    {
                        byte[] buffer = new byte[c_BufferSize];
                        foreach (Item item in items)
                            Write(zip, item, buffer);
                    }
                }
                m_Token.ThrowIfCancellationRequested();
                FileSystemEntry entry = m_Target.GetEntry(temporary) ?? throw new FileNotFoundException($"{temporary} disappeared");
                m_Target.Move(entry, Archive, Overwrite);
                finished = true;
            }
            finally
            {
                if (created && !finished)
                    RemoveTemporary(temporary);
            }
        }

        private void Write(ZipArchive zip, Item item, byte[] buffer)
        {
            CheckPoint();
            if (item.Entry.IsDirectory)
            {
                Create(zip, item);
                return;
            }
            m_Progress.CurrentFile = item.Entry.FullPath;
            ReportProgress(false);
            Stream? input = null;
            // before the file is part of the archive: afterwards it could not be removed any more
            if (!Try(item.Entry.FullPath, () => input = m_Source.OpenRead(item.Entry.FullPath)))
            {
                m_Progress.FilesTotal--;
                m_Progress.BytesTotal -= item.Entry.Length;
                return;
            }
            using (input)
            using (Stream output = Create(zip, item).Open())
            {
                while (true)
                {
                    int read;
                    try
                    {
                        read = input!.Read(buffer, 0, buffer.Length);
                    }
                    catch (Exception ex) when (FileOperation.IsFileError(ex))
                    {
                        throw new IOException($"{item.Entry.FullPath} cannot be read. {ex.Message}", ex);
                    }
                    if (read == 0)
                        break;
                    CheckPoint();
                    output.Write(buffer, 0, read);
                    m_Progress.BytesDone += read;
                    ReportProgress(false);
                }
            }
            m_Progress.FilesDone++;
        }

        private ZipArchiveEntry Create(ZipArchive zip, Item item)
        {
            ZipArchiveEntry entry = zip.CreateEntry(item.Name, item.Entry.IsDirectory ? CompressionLevel.NoCompression : Level);
            DateTime time = item.Entry.LastWriteTimeUtc.ToLocalTime();
            entry.LastWriteTime = new DateTimeOffset(time < s_FirstTime ? s_FirstTime : time > s_LastTime ? s_LastTime : time);
            if (Path.DirectorySeparatorChar == '\\')
            {
                const FileAttributes stored = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Directory | FileAttributes.Archive;
                entry.ExternalAttributes = (int)(item.Entry.Attributes & stored);
            }
#if NET7_0_OR_GREATER
            else if (!OperatingSystem.IsWindows() && (File.Exists(item.Entry.FullPath) || System.IO.Directory.Exists(item.Entry.FullPath)))
            {
                const int directory = 0x4000, file = 0x8000;
                entry.ExternalAttributes = ((item.Entry.IsDirectory ? directory : file) | (int)File.GetUnixFileMode(item.Entry.FullPath)) << 16;
            }
#endif
            return entry;
        }

        private void RemoveTemporary(string path)
        {
            try
            {
                m_Target.DeleteFile(path);
            }
            catch (Exception ex) when (FileOperation.IsFileError(ex))
            {
                m_Result.Errors.Add($"The incomplete file {path} could not be removed: {ex.Message}");
            }
        }
        #endregion
        #region Helper
        /// <summary>false if the file is left out</summary>
        private bool Try(string path, Action action)
        {
            while (true)
            {
                CheckPoint();
                try
                {
                    action();
                    return true;
                }
                catch (Exception ex) when (FileOperation.IsFileError(ex))
                {
                    FileAnswer answer = m_SkipErrors ? new FileAnswer(FileAnswerKind.Skip)
                                        : Ask?.Invoke(new FileQuestion(FileQuestionKind.Error, path, null, null, ex)) ?? new FileAnswer(FileAnswerKind.Skip);
                    if (answer.Kind == FileAnswerKind.Retry)
                        continue;
                    if (answer.Kind == FileAnswerKind.Cancel)
                        throw new OperationCanceledException();
                    m_SkipErrors |= answer.ForAll;
                    m_Result.Skipped++;
                    m_Result.Errors.Add(ex.Message);
                    return false;
                }
            }
        }

        private void CheckPoint()
        {
            m_Token.ThrowIfCancellationRequested();
            if (!m_Running.IsSet)
                m_Running.Wait(m_Token);
        }

        private void ReportProgress(bool force)
        {
            if (ProgressChanged == null || !force && m_ProgressTimer.ElapsedMilliseconds < c_ProgressInterval)
                return;
            m_ProgressTimer.Restart();
            ProgressChanged(m_Progress.Clone());
        }

        private sealed class Item
        {
            public Item(FileSystemEntry entry, string name)
            {
                Entry = entry;
                Name = name;
            }

            public FileSystemEntry Entry { get; }
            /// <summary>name in the archive</summary>
            public string Name { get; }
        }
        #endregion
    }
}
