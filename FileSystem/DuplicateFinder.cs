using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    /// <summary>what duplicates have in common</summary>
    [Flags]
    public enum DuplicateCriteria
    {
        None = 0,
        Name = 1,
        Size = 2,
        /// <summary>the same bytes; empty files are left out</summary>
        Content = 4
    }

    public class DuplicateResult
    {
        /// <summary>each group has at least two files, the groups with the most wasted space are the first ones</summary>
        public IReadOnlyList<IReadOnlyList<FileSystemEntry>> Groups { get; internal set; } = new List<IReadOnlyList<FileSystemEntry>>();
        /// <summary>files that could not be read</summary>
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Finds files that exist several times. The content is only read if the size is the same: first the beginning, then the
    /// complete files that are still equal.
    /// </summary>
    public class DuplicateFinder
    {
        private const int c_BeginningLength = 16 * 1024;
        private const int c_BufferSize = 1024 * 1024;
        private readonly IFileSystem m_FileSystem;

        public DuplicateFinder(IFileSystem fileSystem)
        {
            m_FileSystem = fileSystem;
        }

        /// <summary>number of bytes that were compared, called on the thread of <see cref="Find"/></summary>
        public Action<long>? Progress { get; set; }

        /// <exception cref="OperationCanceledException">it was cancelled</exception>
        public DuplicateResult Find(IEnumerable<FileSystemEntry> files, DuplicateCriteria criteria, CancellationToken token = default)
        {
            if (criteria == DuplicateCriteria.None)
                throw new ArgumentException("no criteria", nameof(criteria));
            DuplicateResult result = new DuplicateResult();
            bool byContent = criteria.HasFlag(DuplicateCriteria.Content);
            bool bySize = byContent || criteria.HasFlag(DuplicateCriteria.Size);
            StringComparer nameComparer = m_FileSystem.IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

            // a file must not be a duplicate of itself
            List<List<FileSystemEntry>> groups = new List<List<FileSystemEntry>>
                                                 {
                                                     files.Where(f => !f.IsDirectory && (!byContent || f.Length > 0))
                                                          .GroupBy(f => f.FullPath, nameComparer).Select(g => g.First()).ToList()
                                                 };
            if (bySize)
                groups = Split(groups, f => f.Length, EqualityComparer<long>.Default);
            if (criteria.HasFlag(DuplicateCriteria.Name))
                groups = Split(groups, f => f.Name, nameComparer);
            if (byContent)
            {
                long compared = 0;
                groups = SplitByHash(groups, c_BeginningLength, ref compared, result.Errors, token);
                // small files are already compared completely
                List<List<FileSystemEntry>> small = groups.Where(g => g[0].Length <= c_BeginningLength).ToList();
                List<List<FileSystemEntry>> large = groups.Where(g => g[0].Length > c_BeginningLength).ToList();
                groups = small.Concat(SplitByHash(large, long.MaxValue, ref compared, result.Errors, token)).ToList();
            }
            result.Groups = groups.Select(g => (IReadOnlyList<FileSystemEntry>)g.OrderBy(f => f.FullPath, StringComparer.CurrentCultureIgnoreCase).ToList())
                                  .OrderByDescending(g => GetWastedSpace(g))
                                  .ThenBy(g => g[0].FullPath, StringComparer.CurrentCultureIgnoreCase)
                                  .ToList();
            return result;
        }

        /// <summary>size of all files of a group except the largest one</summary>
        public static long GetWastedSpace(IReadOnlyList<FileSystemEntry> group) => group.Sum(f => f.Length) - group.Max(f => f.Length);

        private static List<List<FileSystemEntry>> Split<T>(List<List<FileSystemEntry>> groups, Func<FileSystemEntry, T> key, IEqualityComparer<T> comparer)
        {
            return groups.SelectMany(g => g.GroupBy(key, comparer)).Select(g => g.ToList()).Where(g => g.Count > 1).ToList();
        }

        private List<List<FileSystemEntry>> SplitByHash(List<List<FileSystemEntry>> groups, long length, ref long compared, List<string> errors, CancellationToken token)
        {
            List<List<FileSystemEntry>> result = new List<List<FileSystemEntry>>();
            byte[] buffer = new byte[c_BufferSize];
            foreach (List<FileSystemEntry> group in groups)
            {
                Dictionary<string, List<FileSystemEntry>> hashes = new Dictionary<string, List<FileSystemEntry>>();
                foreach (FileSystemEntry file in group)
                {
                    string hash;
                    try
                    {
                        hash = GetHash(file.FullPath, length, buffer, ref compared, token);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                    {
                        errors.Add(ex.Message);
                        continue;
                    }
                    if (!hashes.TryGetValue(hash, out List<FileSystemEntry>? equal))
                        hashes[hash] = equal = new List<FileSystemEntry>();
                    equal.Add(file);
                }
                result.AddRange(hashes.Values.Where(g => g.Count > 1));
            }
            return result;
        }

        private string GetHash(string path, long length, byte[] buffer, ref long compared, CancellationToken token)
        {
            using (Stream stream = m_FileSystem.OpenRead(path))
            using (SHA256 algorithm = SHA256.Create())
            {
                while (length > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
                    if (read == 0)
                        break;
                    algorithm.TransformBlock(buffer, 0, read, null, 0);
                    length -= read;
                    compared += read;
                    Progress?.Invoke(compared);
                }
                algorithm.TransformFinalBlock(buffer, 0, 0);
                return Convert.ToBase64String(algorithm.Hash!);
            }
        }
    }
}
