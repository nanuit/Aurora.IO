using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Aurora.IO.FileSystem
{
    public enum NameCase
    {
        Unchanged,
        Lower,
        Upper,
        /// <summary>first letter of the name</summary>
        First,
        /// <summary>first letter of each word of the name</summary>
        Words
    }

    /// <summary>
    /// Rules for new file names. Placeholders of the masks:
    /// [N] name, [E] extension, [P] name of the directory, [N2-5] characters 2 to 5, [N2-] from character 2 on, [N-3-] the last 3 characters;
    /// [C] counter, [C10+5:3] counter from 10 in steps of 5 with 3 digits;
    /// [Y] [y] [M] [D] [h] [m] [s] time of the last change, also together: [YMD]; [[] and []] brackets.
    /// </summary>
    public class RenameRules
    {
        private static readonly TimeSpan s_Timeout = TimeSpan.FromSeconds(1);

        public string NameMask { get; set; } = "[N]";
        public string ExtensionMask { get; set; } = "[E]";
        /// <summary>replaced in the complete new name, empty: nothing</summary>
        public string Search { get; set; } = string.Empty;
        public string Replace { get; set; } = string.Empty;
        public bool UseRegex { get; set; }
        public bool MatchCase { get; set; }
        public NameCase Case { get; set; }
        public int CounterStart { get; set; } = 1;
        public int CounterStep { get; set; } = 1;
        public int CounterDigits { get; set; } = 1;

        /// <param name="index">position in the list for the counter, beginning with 0</param>
        /// <exception cref="FormatException">a mask or the regular expression is wrong</exception>
        public string Apply(FileSystemEntry entry, int index)
        {
            // ".gitignore" and directories have no extension
            int dot = entry.IsDirectory ? -1 : entry.Name.LastIndexOf('.');
            string name = dot > 0 ? entry.Name.Substring(0, dot) : entry.Name;
            string extension = dot > 0 ? entry.Name.Substring(dot + 1) : string.Empty;
            string newName = Expand(NameMask, entry, name, extension, index);
            string newExtension = entry.IsDirectory ? string.Empty : Expand(ExtensionMask, entry, name, extension, index);
            // only an extension would remain: ".txt" is hardly ever wanted, an empty name is reported by MultiRename
            if (newName.Length == 0)
                return string.Empty;
            string result = newExtension.Length > 0 ? $"{newName}.{newExtension}" : newName;
            if (Search.Length > 0)
            {
                try
                {
                    RegexOptions options = RegexOptions.CultureInvariant | (MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
                    result = Regex.Replace(result, UseRegex ? Search : Regex.Escape(Search), UseRegex ? Replace : Replace.Replace("$", "$$"), options, s_Timeout);
                }
                catch (ArgumentException ex)
                {
                    throw new FormatException($"Wrong regular expression: {ex.Message}", ex);
                }
                catch (RegexMatchTimeoutException ex)
                {
                    throw new FormatException("The regular expression takes too long", ex);
                }
            }
            return ChangeCase(result, entry.IsDirectory);
        }

        private string ChangeCase(string text, bool isDirectory)
        {
            switch (Case)
            {
                case NameCase.Lower:
                    return text.ToLower(CultureInfo.CurrentCulture);
                case NameCase.Upper:
                    return text.ToUpper(CultureInfo.CurrentCulture);
                case NameCase.First:
                case NameCase.Words:
                    int end = isDirectory ? -1 : text.LastIndexOf('.');
                    StringBuilder result = new StringBuilder(text.Length);
                    bool isStart = true;
                    for (int i = 0; i < text.Length; i++)
                    {
                        // the extension is not changed
                        if (end > 0 && i > end)
                            result.Append(text[i]);
                        else
                            result.Append(isStart ? char.ToUpper(text[i], CultureInfo.CurrentCulture) : char.ToLower(text[i], CultureInfo.CurrentCulture));
                        isStart = Case == NameCase.Words ? !char.IsLetterOrDigit(text[i]) && text[i] != '\'' : isStart && !char.IsLetterOrDigit(text[i]);
                    }
                    return result.ToString();
                default:
                    return text;
            }
        }

        private string Expand(string mask, FileSystemEntry entry, string name, string extension, int index)
        {
            StringBuilder result = new StringBuilder();
            for (int i = 0; i < mask.Length; i++)
            {
                if (mask[i] != '[')
                {
                    result.Append(mask[i]);
                    continue;
                }
                // "[]]" is a bracket
                int end = mask.IndexOf(']', Math.Min(i + 1, mask.Length));
                if (end == i + 1 && end + 1 < mask.Length && mask[end + 1] == ']')
                    end++;
                if (end < 0)
                    throw new FormatException($"\"]\" is missing in \"{mask}\"");
                result.Append(GetValue(mask.Substring(i + 1, end - i - 1), entry, name, extension, index));
                i = end;
            }
            return result.ToString();
        }

        private string GetValue(string placeholder, FileSystemEntry entry, string name, string extension, int index)
        {
            if (placeholder == "[" || placeholder == "]")
                return placeholder;
            string arguments = placeholder.Length > 0 ? placeholder.Substring(1) : string.Empty;
            switch (placeholder.Length > 0 ? placeholder[0] : '\0')
            {
                case 'N':
                    return GetPart(name, arguments, placeholder);
                case 'E':
                    return GetPart(extension, arguments, placeholder);
                case 'P':
                    string directory = Path.GetDirectoryName(entry.FullPath) ?? string.Empty;
                    return GetPart(Path.GetFileName(directory), arguments, placeholder);
                case 'C':
                    return GetCounter(arguments, placeholder, index);
                case 'Y':
                case 'y':
                case 'M':
                case 'D':
                case 'h':
                case 'm':
                case 's':
                    return GetTime(entry.LastWriteTimeUtc.ToLocalTime(), placeholder);
                default:
                    throw Unknown(placeholder);
            }
        }

        private static FormatException Unknown(string placeholder) => new FormatException($"Unknown placeholder [{placeholder}]");

        private static string GetPart(string text, string arguments, string placeholder)
        {
            if (arguments.Length == 0)
                return text;
            Match match = Regex.Match(arguments, @"^(?:(?<first>\d{1,5})(?<to>-(?<last>\d{1,5})?)?|-(?<end>\d{1,5})-)$", RegexOptions.CultureInvariant);
            if (!match.Success)
                throw Unknown(placeholder);
            int start;
            int end = text.Length;
            if (match.Groups["end"].Success)
                start = text.Length - int.Parse(match.Groups["end"].Value, CultureInfo.InvariantCulture);
            else
            {
                int first = int.Parse(match.Groups["first"].Value, CultureInfo.InvariantCulture);
                start = first - 1;
                if (!match.Groups["to"].Success)
                    end = first;
                else if (match.Groups["last"].Success)
                    end = int.Parse(match.Groups["last"].Value, CultureInfo.InvariantCulture);
            }
            start = Math.Max(0, start);
            end = Math.Min(end, text.Length);
            return start < end ? text.Substring(start, end - start) : string.Empty;
        }

        private string GetCounter(string arguments, string placeholder, int index)
        {
            Match match = Regex.Match(arguments, @"^(?<start>\d{1,9})?(?:\+(?<step>\d{1,9}))?(?::(?<digits>\d{1,2}))?$", RegexOptions.CultureInvariant);
            if (!match.Success)
                throw Unknown(placeholder);
            int Get(string group, int value) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : value;
            long number = Get("start", CounterStart) + (long)index * Get("step", CounterStep);
            return number.ToString("D" + Math.Max(1, Math.Min(20, Get("digits", CounterDigits))), CultureInfo.InvariantCulture);
        }

        private static string GetTime(DateTime time, string placeholder)
        {
            StringBuilder result = new StringBuilder();
            foreach (char part in placeholder)
            {
                string? format = part switch
                                 {
                                     'Y' => "yyyy",
                                     'y' => "yy",
                                     'M' => "MM",
                                     'D' => "dd",
                                     'h' => "HH",
                                     'm' => "mm",
                                     's' => "ss",
                                     _ => null
                                 };
                if (format == null)
                    throw Unknown(placeholder);
                result.Append(time.ToString(format, CultureInfo.InvariantCulture));
            }
            return result.ToString();
        }
    }

    /// <summary>a file with its new name</summary>
    public class RenameItem
    {
        public RenameItem(FileSystemEntry entry, string newName)
        {
            Entry = entry;
            NewName = newName;
        }

        public FileSystemEntry Entry { get; }
        public string NewName { get; }
        /// <summary>null if the file can be renamed</summary>
        public string? Problem { get; internal set; }
        public bool IsChanged => !string.Equals(Entry.Name, NewName, StringComparison.Ordinal);
    }

    public class RenameResult
    {
        /// <summary>old and new path of the renamed files</summary>
        public List<KeyValuePair<string, string>> Renamed { get; } = new List<KeyValuePair<string, string>>();
        public List<string> Errors { get; } = new List<string>();
    }

    /// <summary>
    /// Renames several files of one directory. Names can also be exchanged ("a" to "b" and "b" to "a"), nothing is overwritten.
    /// </summary>
    public class MultiRename
    {
        private readonly IFileSystem m_FileSystem;
        private readonly StringComparer m_Comparer;

        public MultiRename(IFileSystem fileSystem)
        {
            m_FileSystem = fileSystem;
            m_Comparer = fileSystem.IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        }

        /// <summary>finds names that are wrong, used twice or already exist</summary>
        /// <param name="existing">names of all files of the directory</param>
        public void Check(IReadOnlyList<RenameItem> items, IEnumerable<string> existing)
        {
            Dictionary<string, int> targets = new Dictionary<string, int>(m_Comparer);
            foreach (RenameItem item in items)
                targets[item.NewName] = targets.TryGetValue(item.NewName, out int count) ? count + 1 : 1;
            HashSet<string> others = new HashSet<string>(existing, m_Comparer);
            others.ExceptWith(items.Select(i => i.Entry.Name));
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (RenameItem item in items)
            {
                string name = item.NewName;
                item.Problem = name.Trim().Length == 0 || name == "." || name == ".." ? "The name is empty"
                               : name.IndexOfAny(invalid) >= 0 ? "Contains characters that are not allowed"
                               // Windows removes them, the file would get another name
                               : name.EndsWith(" ", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal) ? "Ends with a space or dot"
                               : targets[name] > 1 ? "Several files would get this name"
                               : others.Contains(name) ? "A file with this name exists" : null;
            }
        }

        /// <summary>renames all changed items, they have to be checked before</summary>
        public RenameResult Execute(IReadOnlyList<RenameItem> items)
        {
            RenameResult result = new RenameResult();
            List<RenameItem> changed = items.Where(i => i.IsChanged && i.Problem == null).ToList();
            HashSet<string> targets = new HashSet<string>(changed.Select(i => i.NewName), m_Comparer);
            // files whose name is needed by another one get a temporary name first
            Dictionary<RenameItem, string> current = new Dictionary<RenameItem, string>();
            foreach (RenameItem item in changed)
            {
                current[item] = item.Entry.FullPath;
                if (!targets.Contains(item.Entry.Name) || m_Comparer.Equals(item.Entry.Name, item.NewName))
                    continue;
                string temporary = GetPath(item, $"~{Guid.NewGuid():N}.part");
                if (Move(item, item.Entry.FullPath, temporary, result))
                    current[item] = temporary;
                else
                    current.Remove(item);
            }
            foreach (RenameItem item in changed)
            {
                if (!current.TryGetValue(item, out string? source))
                    continue;
                string target = GetPath(item, item.NewName);
                if (Move(item, source, target, result))
                    result.Renamed.Add(new KeyValuePair<string, string>(item.Entry.FullPath, target));
                else if (source != item.Entry.FullPath && !Move(item, source, item.Entry.FullPath, result))
                    result.Errors.Add($"{item.Entry.Name} is now called {m_FileSystem.GetName(source)}");
            }
            return result;
        }

        private string GetPath(RenameItem item, string name) => m_FileSystem.Combine(m_FileSystem.GetParent(item.Entry.FullPath) ?? string.Empty, name);

        private bool Move(RenameItem item, string source, string target, RenameResult result)
        {
            try
            {
                FileSystemEntry entry = m_FileSystem.GetEntry(source) ?? throw new FileNotFoundException($"{source} does not exist");
                m_FileSystem.Move(entry, target, false);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                result.Errors.Add($"{item.Entry.Name}: {ex.Message}");
                return false;
            }
        }
    }
}
