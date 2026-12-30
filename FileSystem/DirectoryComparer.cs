using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    public enum DifferenceKind
    {
        Equal,
        /// <summary>does not exist on the right side</summary>
        LeftOnly,
        /// <summary>does not exist on the left side</summary>
        RightOnly,
        /// <summary>different, the left file was changed later</summary>
        LeftNewer,
        /// <summary>different, the right file was changed later</summary>
        RightNewer,
        /// <summary>different with the same time, or a file on one side and a directory on the other one</summary>
        Different
    }

    /// <summary>a file or directory of the compared directories</summary>
    public class DirectoryDifference
    {
        public DirectoryDifference(string relativePath, FileSystemEntry? left, FileSystemEntry? right, DifferenceKind kind)
        {
            RelativePath = relativePath;
            Left = left;
            Right = right;
            Kind = kind;
        }

        /// <summary>path below the compared directories</summary>
        public string RelativePath { get; }
        /// <summary>null if it does not exist</summary>
        public FileSystemEntry? Left { get; }
        /// <summary>null if it does not exist</summary>
        public FileSystemEntry? Right { get; }
        public DifferenceKind Kind { get; }
        public bool IsDirectory => (Left ?? Right)?.IsDirectory == true;

        public override string ToString() => $"{RelativePath}: {Kind}";
    }

    public class DirectoryCompareOptions
    {
        public bool SubDirectories { get; set; } = true;
        /// <summary>file name masks, empty: all files</summary>
        public string Pattern { get; set; } = string.Empty;
        /// <summary>masks of directories that are left out, e.g. "bin;obj;.git"</summary>
        public string ExcludedDirectories { get; set; } = string.Empty;
        /// <summary>compares the bytes of files with the same size, their time does not matter</summary>
        public bool CompareContent { get; set; }
        /// <summary>files with the same size are equal, also with different times</summary>
        public bool IgnoreTime { get; set; }
        /// <summary>FAT drives (USB sticks) store the time in steps of 2 seconds</summary>
        public TimeSpan TimeTolerance { get; set; } = TimeSpan.FromSeconds(2);
    }

    public class DirectoryCompareResult
    {
        public bool Cancelled { get; internal set; }
        public int DirectoriesCompared { get; internal set; }
        /// <summary>
        /// Files and directories that could not be read. They are not part of the differences: nothing is known about them.
        /// </summary>
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Compares two directories, also of different file systems. Links to directories are not followed.
    /// </summary>
    public class DirectoryComparer
    {
        private const int c_BufferSize = 256 * 1024;
        private readonly IFileSystem m_Left;
        private readonly IFileSystem m_Right;
        private readonly DirectoryCompareOptions m_Options;
        private readonly WildcardPattern m_Pattern;
        private readonly WildcardPattern? m_ExcludedDirectories;
        private readonly bool m_HasPattern;
        private readonly StringComparer m_Names;
        private byte[]? m_LeftBuffer;
        private byte[]? m_RightBuffer;

        public DirectoryComparer(IFileSystem left, IFileSystem right, DirectoryCompareOptions options)
        {
            m_Left = left;
            m_Right = right;
            m_Options = options;
            m_Pattern = new WildcardPattern(options.Pattern);
            string pattern = options.Pattern.Trim();
            m_HasPattern = pattern.Length > 0 && pattern != "*" && pattern != "*.*";
            if (options.ExcludedDirectories.Trim().Length > 0)
                m_ExcludedDirectories = new WildcardPattern(options.ExcludedDirectories);
            m_Names = left.IsCaseSensitive && right.IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        }

        /// <summary>also called for equal files, on the thread of <see cref="Run"/></summary>
        public Action<DirectoryDifference>? Found { get; set; }
        /// <summary>relative path of the directory that is compared now, called on the thread of <see cref="Run"/></summary>
        public Action<string>? DirectoryChanged { get; set; }

        public DirectoryCompareResult Run(string leftDirectory, string rightDirectory, CancellationToken token = default)
        {
            DirectoryCompareResult result = new DirectoryCompareResult();
            Stack<Pair> open = new Stack<Pair>();
            open.Push(new Pair(string.Empty, leftDirectory, rightDirectory));
            try
            {
                while (open.Count > 0)
                    Compare(open.Pop(), open, result, token);
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
            }
            return result;
        }

        private void Compare(Pair pair, Stack<Pair> open, DirectoryCompareResult result, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            DirectoryChanged?.Invoke(pair.RelativePath);
            Dictionary<string, FileSystemEntry> left;
            Dictionary<string, FileSystemEntry> right;
            try
            {
                left = Read(m_Left, pair.Left, token);
                right = Read(m_Right, pair.Right, token);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                // without one side everything of the other one would look like a difference
                result.Errors.Add(ex.Message);
                return;
            }
            result.DirectoriesCompared++;
            List<Pair> directories = new List<Pair>();
            foreach (string name in left.Keys.Union(right.Keys, m_Names).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ThenBy(n => n, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                left.TryGetValue(name, out FileSystemEntry? leftEntry);
                right.TryGetValue(name, out FileSystemEntry? rightEntry);
                string path = pair.RelativePath.Length == 0 ? name : Path.Combine(pair.RelativePath, name);
                bool isLeftDirectory = leftEntry?.IsDirectory == true;
                bool isRightDirectory = rightEntry?.IsDirectory == true;
                if (isLeftDirectory && (isRightDirectory || rightEntry == null) || isRightDirectory && leftEntry == null)
                {
                    CompareDirectories(path, name, leftEntry, rightEntry, directories);
                    continue;
                }
                if (!m_Pattern.IsMatch(name))
                    continue;
                try
                {
                    Found?.Invoke(new DirectoryDifference(path, leftEntry, rightEntry, GetKind(leftEntry, rightEntry, token)));
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    result.Errors.Add(ex.Message);
                }
            }
            for (int i = directories.Count - 1; i >= 0; i--)
                open.Push(directories[i]);
        }

        private void CompareDirectories(string path, string name, FileSystemEntry? left, FileSystemEntry? right, List<Pair> directories)
        {
            if (!m_Options.SubDirectories || m_ExcludedDirectories?.IsMatch(name) == true)
                return;
            bool isLink = left?.IsLink == true || right?.IsLink == true;
            DifferenceKind kind = left == null ? DifferenceKind.RightOnly : right == null ? DifferenceKind.LeftOnly
                                  : left.IsLink != right.IsLink ? DifferenceKind.Different : DifferenceKind.Equal;
            // with a mask only files are of interest; equal directories are nothing to report
            if (kind != DifferenceKind.Equal && !m_HasPattern)
                Found?.Invoke(new DirectoryDifference(path, left, right, kind));
            if (!isLink)
                directories.Add(new Pair(path, left?.FullPath, right?.FullPath));
        }

        private Dictionary<string, FileSystemEntry> Read(IFileSystem fileSystem, string? directory, CancellationToken token)
        {
            Dictionary<string, FileSystemEntry> entries = new Dictionary<string, FileSystemEntry>(m_Names);
            if (directory == null)
                return entries;
            foreach (FileSystemEntry entry in fileSystem.List(directory, token))
                entries[entry.Name] = entry;
            return entries;
        }

        private DifferenceKind GetKind(FileSystemEntry? left, FileSystemEntry? right, CancellationToken token)
        {
            if (left == null)
                return DifferenceKind.RightOnly;
            if (right == null)
                return DifferenceKind.LeftOnly;
            if (left.IsDirectory != right.IsDirectory)
                return DifferenceKind.Different;
            TimeSpan difference = left.LastWriteTimeUtc - right.LastWriteTimeUtc;
            bool isSameTime = difference.Duration() <= m_Options.TimeTolerance;
            bool isEqual = left.Length == right.Length && (m_Options.CompareContent ? HasSameContent(left, right, token) : isSameTime || m_Options.IgnoreTime);
            if (isEqual)
                return DifferenceKind.Equal;
            return isSameTime ? DifferenceKind.Different : difference > TimeSpan.Zero ? DifferenceKind.LeftNewer : DifferenceKind.RightNewer;
        }

        private bool HasSameContent(FileSystemEntry left, FileSystemEntry right, CancellationToken token)
        {
            m_LeftBuffer ??= new byte[c_BufferSize];
            m_RightBuffer ??= new byte[c_BufferSize];
            using (Stream leftStream = m_Left.OpenRead(left.FullPath))
            using (Stream rightStream = m_Right.OpenRead(right.FullPath))
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int leftCount = ReadFully(leftStream, m_LeftBuffer);
                    int rightCount = ReadFully(rightStream, m_RightBuffer);
                    if (leftCount != rightCount || !AreEqual(m_LeftBuffer, m_RightBuffer, leftCount))
                        return false;
                    if (leftCount < m_LeftBuffer.Length)
                        return true;
                }
            }
        }

        private static bool AreEqual(byte[] left, byte[] right, int count)
        {
#if NET6_0_OR_GREATER
            return left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count));
#else
            for (int i = 0; i < count; i++)
            {
                if (left[i] != right[i])
                    return false;
            }
            return true;
#endif
        }

        private static int ReadFully(Stream stream, byte[] buffer)
        {
            int count = 0;
            int read;
            while (count < buffer.Length && (read = stream.Read(buffer, count, buffer.Length - count)) > 0)
                count += read;
            return count;
        }

        private static bool IsFileError(Exception ex) => ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is NotSupportedException;

        /// <summary>directories with the same relative path, null if one does not exist</summary>
        private class Pair
        {
            public Pair(string relativePath, string? left, string? right)
            {
                RelativePath = relativePath;
                Left = left;
                Right = right;
            }

            public string RelativePath { get; }
            public string? Left { get; }
            public string? Right { get; }
        }
    }
}
