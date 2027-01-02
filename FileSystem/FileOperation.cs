using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// Copies, moves or deletes files and directories with progress, questions and cancellation.
    /// A file is written under a temporary name first: a cancelled or failed copy never damages an existing target file.
    /// A moved source is only deleted after its copy is complete.
    /// </summary>
    public class FileOperation : IFileOperation
    {
        #region Private Members
        private const int c_BufferSize = 1024 * 1024;
        private const int c_ProgressInterval = 100;

        private readonly IFileSystem m_Source;
        private readonly IFileSystem m_Target;
        private readonly IReadOnlyList<FileOperationItem> m_Items;
        private readonly Dictionary<FileQuestionKind, FileAnswer> m_AnswersForAll = new Dictionary<FileQuestionKind, FileAnswer>();
        private readonly ManualResetEventSlim m_Running = new ManualResetEventSlim(true);
        private readonly FileOperationProgress m_Progress = new FileOperationProgress();
        private readonly Stopwatch m_ProgressTimer = new Stopwatch();
        private FileOperationResult m_Result = new FileOperationResult();
        private CancellationToken m_Token;
        private byte[]? m_Buffer;
        #endregion
        #region To life and die in starlight
        public FileOperation(FileOperationType type, IFileSystem source, IFileSystem target, IEnumerable<FileOperationItem> items)
        {
            Type = type;
            m_Source = source ?? throw new ArgumentNullException(nameof(source));
            m_Target = target ?? throw new ArgumentNullException(nameof(target));
            m_Items = items.ToArray();
        }

        public static FileOperation Delete(IFileSystem fileSystem, IEnumerable<string> paths)
        {
            return new FileOperation(FileOperationType.Delete, fileSystem, fileSystem, paths.Select(p => new FileOperationItem(p)));
        }
        #endregion
        #region Properties
        public FileOperationType Type { get; }

        /// <summary>
        /// Called on the thread of <see cref="Run"/> if a decision is needed. Without it every problem is skipped, nothing is
        /// overwritten.
        /// </summary>
        public Func<FileQuestion, FileAnswer>? Ask { get; set; }

        /// <summary>called on the thread of <see cref="Run"/>, a few times per second</summary>
        public Action<FileOperationProgress>? ProgressChanged { get; set; }

        public bool IsPaused => !m_Running.IsSet;
        #endregion
        #region Public Methods
        public void Pause() => m_Running.Reset();
        public void Resume() => m_Running.Set();

        /// <summary>does the work on the calling thread</summary>
        public FileOperationResult Run(CancellationToken token = default)
        {
            m_Token = token;
            m_Result = new FileOperationResult();
            m_ProgressTimer.Restart();
            try
            {
                foreach (FileOperationItem item in m_Items)
                    Guard(item.Source, () => Count(item));
                foreach (FileOperationItem item in m_Items)
                    Guard(item.Source, () => Process(item));
                ReportProgress(true);
            }
            catch (OperationCanceledException)
            {
                m_Result.Cancelled = true;
            }
            m_Result.FilesDone = m_Progress.FilesDone;
            return m_Result;
        }
        #endregion
        #region Preparation
        private void Count(FileOperationItem item)
        {
            FileSystemEntry? entry = m_Source.GetEntry(item.Source);
            if (entry == null)
                return;
            if (Type == FileOperationType.Move && CanRename(entry, item.Target))
                m_Progress.FilesTotal++;
            else
                Count(entry);
        }

        private void Count(FileSystemEntry entry)
        {
            CheckPoint();
            if (entry.IsDirectory && !entry.IsLink)
            {
                IReadOnlyList<FileSystemEntry> children;
                try
                {
                    children = m_Source.List(entry.FullPath, m_Token);
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    // reported when the directory is processed
                    return;
                }
                foreach (FileSystemEntry child in children)
                    Count(child);
                return;
            }
            m_Progress.FilesTotal++;
            if (Type != FileOperationType.Delete && !entry.IsDirectory)
                m_Progress.BytesTotal += entry.Length;
        }

        /// <summary>moved as a whole without touching the content</summary>
        private bool CanRename(FileSystemEntry source, string target)
        {
            return ReferenceEquals(m_Source, m_Target) && m_Target.GetEntry(target) == null &&
                   m_Source.IsSameVolume(ParentOf(m_Source, source.FullPath), ParentOf(m_Target, target));
        }

        private static string ParentOf(IFileSystem fileSystem, string path) => fileSystem.GetParent(path) ?? path;
        #endregion
        #region Copy and Move
        private bool Process(FileOperationItem item)
        {
            FileSystemEntry source = m_Source.GetEntry(item.Source) ?? throw new FileNotFoundException($"{item.Source} does not exist");
            if (Type == FileOperationType.Delete)
                return Delete(source);

            string targetParent = ParentOf(m_Target, item.Target);
            m_Target.CreateDirectory(targetParent);
            Context context = new Context();
            if (ReferenceEquals(m_Source, m_Target))
            {
                string sourceParent = ParentOf(m_Source, source.FullPath);
                context.RealSource = m_Source.Combine(m_Source.GetRealPath(sourceParent), source.Name);
                context.RealTarget = m_Target.Combine(m_Target.GetRealPath(targetParent), m_Target.GetName(item.Target));
                context.SameVolume = m_Source.IsSameVolume(sourceParent, targetParent);
            }
            // only upper and lower case of the name changes: the target "exists", but it is the source
            if (Type == FileOperationType.Move && context.RealSource != null && IsSame(context.RealSource, context.RealTarget!) &&
                !string.Equals(context.RealSource, context.RealTarget, StringComparison.Ordinal))
            {
                m_Source.Move(source, item.Target, false);
                FileDone(source);
                return true;
            }
            return Transfer(source, item.Target, context);
        }

        /// <returns>true if everything arrived at the target</returns>
        private bool Transfer(FileSystemEntry source, string target, Context context)
        {
            CheckPoint();
            if (context.RealSource != null)
            {
                if (IsSame(context.RealSource, context.RealTarget!))
                    throw new IOException($"{source.FullPath}: source and target are the same");
                if (source.IsDirectory && !source.IsLink && IsInside(context.RealTarget!, context.RealSource))
                    throw new IOException($"{source.FullPath} cannot be placed into itself");
            }
            if (!source.IsDirectory)
                return TransferFile(source, target, context);
            return source.IsLink ? TransferDirectoryLink(source, target, context) : TransferDirectory(source, target, context);
        }

        private bool TransferDirectoryLink(FileSystemEntry source, string target, Context context)
        {
            if (m_Target.GetEntry(target) != null)
                throw new IOException($"{target} already exists");
            if (!ReferenceEquals(m_Source, m_Target))
                throw new IOException($"The directory link {source.FullPath} cannot be transferred");
            if (Type == FileOperationType.Move && context.SameVolume)
                m_Source.Move(source, target, false);
            else
            {
                m_Target.CopyDirectoryLink(source.FullPath, target);
                if (Type == FileOperationType.Move)
                    m_Source.DeleteDirectory(source.FullPath);
            }
            FileDone(source);
            return true;
        }

        private bool TransferDirectory(FileSystemEntry source, string target, Context context)
        {
            FileSystemEntry? existing = m_Target.GetEntry(target);
            if (existing != null && !existing.IsDirectory)
                throw new IOException($"{target} is a file, the directory cannot be created");
            if (existing == null && Type == FileOperationType.Move && context.SameVolume)
            {
                m_Source.Move(source, target, false);
                m_Progress.FilesDone++;
                ReportProgress(false);
                return true;
            }
            // read first: nothing is created for a directory that cannot be read
            IReadOnlyList<FileSystemEntry> children = m_Source.List(source.FullPath, m_Token);
            if (existing == null)
                m_Target.CreateDirectory(target);
            // the existing directory may be a link to somewhere else, even to the source
            bool sameVolume = context.SameVolume;
            string? realTarget = context.RealTarget;
            if (existing != null && existing.IsLink && context.RealSource != null)
            {
                realTarget = m_Target.GetRealPath(target);
                if (IsSame(context.RealSource, realTarget) || IsInside(realTarget, context.RealSource))
                    throw new IOException($"{target} is a link to the source");
                sameVolume = m_Source.IsSameVolume(source.FullPath, target);
            }

            bool complete = true;
            foreach (FileSystemEntry child in children)
            {
                Context childContext = new Context
                                       {
                                           SameVolume = sameVolume,
                                           RealSource = context.RealSource == null ? null : m_Source.Combine(context.RealSource, child.Name),
                                           RealTarget = realTarget == null ? null : m_Target.Combine(realTarget, child.Name)
                                       };
                complete &= Guard(child.FullPath, () => Transfer(child, m_Target.Combine(target, child.Name), childContext));
            }
            if (existing == null)
                m_Target.SetMetadata(target, source);
            if (Type == FileOperationType.Move && complete)
                RemoveDirectory(source);
            return complete;
        }

        private bool TransferFile(FileSystemEntry source, string target, Context context)
        {
            m_Progress.CurrentFile = source.FullPath;
            ReportProgress(false);
            FileSystemEntry? existing = m_Target.GetEntry(target);
            if (existing != null)
            {
                if (existing.IsDirectory)
                    throw new IOException($"{target} is a directory, the file cannot be created");
                switch (GetAnswer(new FileQuestion(FileQuestionKind.TargetExists, target, source, existing, null)).Kind)
                {
                    case FileAnswerKind.Overwrite:
                        break;
                    case FileAnswerKind.OverwriteOlder when source.LastWriteTimeUtc > existing.LastWriteTimeUtc:
                        break;
                    case FileAnswerKind.Rename:
                        target = GetFreeName(target);
                        existing = null;
                        break;
                    default:
                        return Skip(source);
                }
                if (existing != null && existing.IsReadOnly)
                {
                    if (!MayChangeReadOnly(existing))
                        return Skip(source);
                    m_Target.ClearReadOnly(target);
                }
            }

            if (Type == FileOperationType.Move && context.SameVolume)
                m_Source.Move(source, target, existing != null);
            else
            {
                CopyContent(source, target, existing != null);
                if (Type == FileOperationType.Move)
                {
                    if (source.IsReadOnly)
                        m_Source.ClearReadOnly(source.FullPath);
                    m_Source.DeleteFile(source.FullPath);
                }
                m_Progress.FilesDone++;
                ReportProgress(false);
                return true;
            }
            FileDone(source);
            return true;
        }

        private void CopyContent(FileSystemEntry source, string target, bool overwrite)
        {
            if (m_Target is IDirectFileSystem direct && direct.NeedsFinalName(target))
            {
                CopyDirect(direct, source, target, overwrite);
                return;
            }
            string temporary = m_Target.Combine(ParentOf(m_Target, target), $"{Guid.NewGuid():N}.part");
            long bytesBefore = m_Progress.BytesDone;
            bool finished = false;
            bool created = false;
            try
            {
                using (Stream input = m_Source.OpenRead(source.FullPath))
                using (Stream output = m_Target is ISizedFileSystem sized ? sized.CreateFile(temporary, source.Length) : m_Target.CreateFile(temporary))
                {
                    created = true;
                    CopyStream(input, output);
                }
                m_Target.SetMetadata(temporary, source);
                FileSystemEntry entry = m_Target.GetEntry(temporary) ?? throw new FileNotFoundException($"{temporary} disappeared");
                m_Target.Move(entry, target, overwrite);
                finished = true;
            }
            finally
            {
                if (!finished)
                {
                    m_Progress.BytesDone = bytesBefore;
                    if (created)
                        RemoveTemporary(temporary);
                }
            }
        }

        /// <summary>writes the file with its final name</summary>
        private void CopyDirect(IDirectFileSystem direct, FileSystemEntry source, string target, bool overwrite)
        {
            long bytesBefore = m_Progress.BytesDone;
            bool finished = false;
            bool created = false;
            try
            {
                // first the source: if it cannot be read, an existing target stays as it is
                using (Stream input = m_Source.OpenRead(source.FullPath))
                using (Stream output = direct.CreateDirect(target, source, overwrite))
                {
                    created = true;
                    CopyStream(input, output);
                }
                finished = true;
            }
            finally
            {
                if (!finished && created)
                {
                    m_Progress.BytesDone = bytesBefore;
                    RemoveTemporary(target);
                }
            }
        }

        private void CopyStream(Stream input, Stream output)
        {
            m_Buffer ??= new byte[c_BufferSize];
            int read;
            while ((read = input.Read(m_Buffer, 0, m_Buffer.Length)) > 0)
            {
                CheckPoint();
                output.Write(m_Buffer, 0, read);
                m_Progress.BytesDone += read;
                ReportProgress(false);
            }
        }

        private void RemoveTemporary(string path)
        {
            try
            {
                FileSystemEntry? entry = m_Target.GetEntry(path);
                if (entry == null)
                    return;
                if (entry.IsReadOnly)
                    m_Target.ClearReadOnly(path);
                m_Target.DeleteFile(path);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                m_Result.Errors.Add($"The incomplete file {path} could not be removed: {ex.Message}");
            }
        }

        private string GetFreeName(string path)
        {
            string directory = ParentOf(m_Target, path);
            string name = m_Target.GetName(path);
            string extension = Path.GetExtension(name);
            string baseName = name.Substring(0, name.Length - extension.Length);
            // ".gitignore" has no extension
            if (baseName.Length == 0)
            {
                baseName = name;
                extension = string.Empty;
            }
            for (int number = 2;; number++)
            {
                string candidate = m_Target.Combine(directory, $"{baseName} ({number}){extension}");
                if (m_Target.GetEntry(candidate) == null)
                    return candidate;
            }
        }
        #endregion
        #region Delete
        private bool Delete(FileSystemEntry entry)
        {
            CheckPoint();
            m_Progress.CurrentFile = entry.FullPath;
            ReportProgress(false);
            if (entry.IsDirectory)
            {
                // the content behind a link is never touched
                if (entry.IsLink)
                {
                    m_Source.DeleteDirectory(entry.FullPath);
                    m_Progress.FilesDone++;
                    return true;
                }
                bool complete = true;
                foreach (FileSystemEntry child in m_Source.List(entry.FullPath, m_Token))
                    complete &= Guard(child.FullPath, () => Delete(child));
                if (complete)
                    RemoveDirectory(entry);
                return complete;
            }
            if (entry.IsReadOnly && !entry.IsLink)
            {
                if (!MayChangeReadOnly(entry))
                {
                    m_Result.Skipped++;
                    return false;
                }
                m_Source.ClearReadOnly(entry.FullPath);
            }
            m_Source.DeleteFile(entry.FullPath);
            m_Progress.FilesDone++;
            return true;
        }

        private void RemoveDirectory(FileSystemEntry directory)
        {
            // Windows marks directories with own icons as read only
            if (directory.IsReadOnly)
                m_Source.ClearReadOnly(directory.FullPath);
            m_Source.DeleteDirectory(directory.FullPath);
        }
        #endregion
        #region Helper
        private bool MayChangeReadOnly(FileSystemEntry entry)
        {
            return GetAnswer(new FileQuestion(FileQuestionKind.ReadOnly, entry.FullPath, null, entry, null)).Kind == FileAnswerKind.Overwrite;
        }

        private bool Skip(FileSystemEntry source)
        {
            m_Result.Skipped++;
            m_Progress.BytesDone += source.Length;
            m_Progress.FilesTotal--;
            return false;
        }

        private void FileDone(FileSystemEntry source)
        {
            m_Progress.FilesDone++;
            if (!source.IsDirectory && m_Progress.BytesTotal > 0)
                m_Progress.BytesDone += source.Length;
            ReportProgress(false);
        }

        /// <summary>executes an action, the user decides what happens if it fails</summary>
        private void Guard(string path, Action action)
        {
            Guard(path, () =>
                        {
                            action();
                            return true;
                        });
        }

        private bool Guard(string path, Func<bool> action)
        {
            while (true)
            {
                CheckPoint();
                try
                {
                    return action();
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    FileAnswer answer = GetAnswer(new FileQuestion(FileQuestionKind.Error, path, null, null, ex));
                    if (answer.Kind == FileAnswerKind.Retry)
                        continue;
                    m_Result.Errors.Add(ex.Message);
                    return false;
                }
            }
        }

        private FileAnswer GetAnswer(FileQuestion question)
        {
            if (m_AnswersForAll.TryGetValue(question.Kind, out FileAnswer? known))
                return known;
            FileAnswer answer = Ask?.Invoke(question) ?? new FileAnswer(FileAnswerKind.Skip);
            if (answer.Kind == FileAnswerKind.Cancel)
                throw new OperationCanceledException();
            // retrying everything for ever would never end
            if (answer.ForAll && answer.Kind != FileAnswerKind.Retry)
                m_AnswersForAll[question.Kind] = answer;
            return answer;
        }

        internal static bool IsFileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is NotSupportedException || ex is ArgumentException;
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

        private bool IsSame(string path1, string path2)
        {
            return string.Equals(path1, path2, m_Source.IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        private bool IsInside(string path, string directory)
        {
            string prefix = directory.TrimEnd('/', '\\');
            return path.Length > prefix.Length && (path[prefix.Length] == '/' || path[prefix.Length] == '\\') &&
                   IsSame(path.Substring(0, prefix.Length), prefix);
        }

        /// <summary>real locations of source and target, null if they are in different file systems</summary>
        private class Context
        {
            public string? RealSource;
            public string? RealTarget;
            public bool SameVolume;
        }
        #endregion
    }
}
