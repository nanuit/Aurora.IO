using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// File name masks: "*.cs;*.txt" matches one of them, everything after "|" is excluded ("*.*|*.bak;*.tmp").
    /// "*.*" also matches names without extension.
    /// </summary>
    public class WildcardPattern
    {
        private readonly Regex[] m_Include;
        private readonly Regex[] m_Exclude;

        public WildcardPattern(string pattern, bool ignoreCase = true)
        {
            string[] parts = (pattern ?? string.Empty).Split(new[] { '|' }, 2);
            m_Include = Parse(parts[0], ignoreCase);
            m_Exclude = parts.Length > 1 ? Parse(parts[1], ignoreCase) : new Regex[0];
        }

        public bool IsMatch(string name)
        {
            return (m_Include.Length == 0 || m_Include.Any(r => r.IsMatch(name))) && !m_Exclude.Any(r => r.IsMatch(name));
        }

        private static Regex[] Parse(string masks, bool ignoreCase)
        {
            RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Singleline | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
            return masks.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(m => m.Trim())
                        .Where(m => m.Length > 0)
                        .Select(m => m == "*.*" ? "*" : m)
                        .Select(m => new Regex("^" + Regex.Escape(m).Replace(@"\*", ".*").Replace(@"\?", ".") + @"\z", options))
                        .ToArray();
        }
    }
}
