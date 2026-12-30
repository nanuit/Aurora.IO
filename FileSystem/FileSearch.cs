using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Aurora.IO.Text;

namespace Aurora.IO.FileSystem
{
    public class FileSearchOptions
    {
        public string Directory { get; set; } = string.Empty;
        /// <summary>file name masks like "*.cs;*.txt|*.bak"; a mask without wildcards matches a part of the name</summary>
        public string Pattern { get; set; } = string.Empty;
        /// <summary>text the file has to contain, empty: the content is not read</summary>
        public string Text { get; set; } = string.Empty;
        public bool MatchCase { get; set; }
        public bool SubDirectories { get; set; } = true;
        /// <summary>levels of subdirectories, 0: only the directory itself, null: all</summary>
        public int? MaxDepth { get; set; }
        /// <summary>masks of directories that are not searched, e.g. "bin;obj;.git"</summary>
        public string ExcludedDirectories { get; set; } = string.Empty;
        /// <summary>directories are not found, but searched</summary>
        public bool OnlyFiles { get; set; }
        public long? MinSize { get; set; }
        public long? MaxSize { get; set; }
        public DateTime? ModifiedAfterUtc { get; set; }
        /// <summary>this time itself is not included</summary>
        public DateTime? ModifiedBeforeUtc { get; set; }
        /// <summary>all of these attributes have to be set</summary>
        public FileAttributes RequiredAttributes { get; set; }
        /// <summary>none of these attributes may be set</summary>
        public FileAttributes ExcludedAttributes { get; set; }
    }

    public class FileSearchResult
    {
        public bool Cancelled { get; internal set; }
        public int Found { get; internal set; }
        public int DirectoriesSearched { get; internal set; }
        /// <summary>files and directories that could not be read</summary>
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Searches files and directories by name, content, size and time. Links to directories are not followed.
    /// </summary>
    public class FileSearch
    {
        private const int c_TextBlock = 64 * 1024;
        private readonly IFileSystem m_FileSystem;
        private readonly FileSearchOptions m_Options;
        private readonly WildcardPattern m_Pattern;
        private readonly WildcardPattern? m_ExcludedDirectories;
        private readonly bool m_OnlyFiles;

        public FileSearch(IFileSystem fileSystem, FileSearchOptions options)
        {
            m_FileSystem = fileSystem;
            m_Options = options;
            m_Pattern = new WildcardPattern(ExpandPattern(options.Pattern));
            if (options.ExcludedDirectories.Trim().Length > 0)
                m_ExcludedDirectories = new WildcardPattern(options.ExcludedDirectories);
            m_OnlyFiles = options.OnlyFiles || options.Text.Length > 0 || options.MinSize != null || options.MaxSize != null;
        }

        /// <summary>called on the thread of <see cref="Run"/></summary>
        public Action<FileSystemEntry>? Found { get; set; }
        /// <summary>directory that is searched now, called on the thread of <see cref="Run"/></summary>
        public Action<string>? DirectoryChanged { get; set; }

        public FileSearchResult Run(CancellationToken token = default)
        {
            FileSearchResult result = new FileSearchResult();
            // a stack instead of recursion: the depth does not matter
            Stack<KeyValuePair<string, int>> open = new Stack<KeyValuePair<string, int>>();
            open.Push(new KeyValuePair<string, int>(m_Options.Directory, 0));
            try
            {
                while (open.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    KeyValuePair<string, int> next = open.Pop();
                    string directory = next.Key;
                    DirectoryChanged?.Invoke(directory);
                    IReadOnlyList<FileSystemEntry> entries;
                    try
                    {
                        entries = m_FileSystem.List(directory, token);
                    }
                    catch (Exception ex) when (IsFileError(ex))
                    {
                        result.Errors.Add(ex.Message);
                        continue;
                    }
                    result.DirectoriesSearched++;
                    foreach (FileSystemEntry entry in entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (!IsMatch(entry, token))
                                continue;
                        }
                        catch (Exception ex) when (IsFileError(ex))
                        {
                            result.Errors.Add(ex.Message);
                            continue;
                        }
                        result.Found++;
                        Found?.Invoke(entry);
                    }
                    if (!m_Options.SubDirectories || next.Value >= m_Options.MaxDepth)
                        continue;
                    foreach (FileSystemEntry entry in entries.Where(e => e.IsDirectory && !e.IsLink && m_ExcludedDirectories?.IsMatch(e.Name) != true)
                                                             .OrderByDescending(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
                        open.Push(new KeyValuePair<string, int>(entry.FullPath, next.Value + 1));
                }
            }
            catch (OperationCanceledException)
            {
                result.Cancelled = true;
            }
            return result;
        }

        private bool IsMatch(FileSystemEntry entry, CancellationToken token)
        {
            if (!m_Pattern.IsMatch(entry.Name) || entry.IsDirectory && m_OnlyFiles)
                return false;
            if (entry.Length < m_Options.MinSize || entry.Length > m_Options.MaxSize || entry.LastWriteTimeUtc < m_Options.ModifiedAfterUtc ||
                entry.LastWriteTimeUtc >= m_Options.ModifiedBeforeUtc)
                return false;
            if ((entry.Attributes & m_Options.RequiredAttributes) != m_Options.RequiredAttributes || (entry.Attributes & m_Options.ExcludedAttributes) != 0)
                return false;
            return m_Options.Text.Length == 0 || ContainsText(entry.FullPath, token);
        }

        private bool ContainsText(string path, CancellationToken token)
        {
            StringComparison comparison = m_Options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            string text = m_Options.Text;
            TextFormat format;
            Stream stream = m_FileSystem.OpenRead(path);
            try
            {
                byte[] beginning = new byte[c_TextBlock];
                int count = 0;
                int read;
                while (count < beginning.Length && (read = stream.Read(beginning, count, beginning.Length - count)) > 0)
                    count += read;
                format = TextFormat.Detect(beginning, count, count == beginning.Length);
                if (stream.CanSeek)
                    stream.Position = format.PreambleLength;
                else
                {
                    // files of an archive: begin again
                    stream.Dispose();
                    stream = m_FileSystem.OpenRead(path);
                    for (int rest = format.PreambleLength; rest > 0 && (read = stream.Read(beginning, 0, rest)) > 0;)
                        rest -= read;
                }
                using (StreamReader reader = new StreamReader(stream, format.Encoding, false, c_TextBlock))
                {
                    // a match may be divided between two blocks
                    int overlap = text.Length - 1;
                    char[] buffer = new char[c_TextBlock + overlap];
                    int length = 0;
                    while ((read = reader.ReadBlock(buffer, length, buffer.Length - length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        length += read;
                        if (new string(buffer, 0, length).IndexOf(text, comparison) >= 0)
                            return true;
                        int rest = Math.Min(overlap, length);
                        Array.Copy(buffer, length - rest, buffer, 0, rest);
                        length = rest;
                    }
                }
            }
            finally
            {
                stream.Dispose();
            }
            return false;
        }

        private static string ExpandPattern(string pattern)
        {
            string[] parts = pattern.Split(new[] { '|' }, 2);
            return string.Join("|", parts.Select(p => string.Join(";", p.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                                                                        .Select(m => m.Trim())
                                                                        .Where(m => m.Length > 0)
                                                                        .Select(m => m.IndexOfAny(new[] { '*', '?' }) < 0 ? $"*{m}*" : m))));
        }

        private static bool IsFileError(Exception ex) => ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is NotSupportedException;
    }
}
