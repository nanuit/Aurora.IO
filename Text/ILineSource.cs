using System;
using System.Threading;

namespace Aurora.IO.Text
{
    /// <summary>
    /// lines that are read when they are needed, for files of any size
    /// </summary>
    public interface ILineSource : IDisposable
    {
        /// <summary>number of lines known so far</summary>
        long Count { get; }

        /// <summary>false as long as <see cref="Count"/> is still growing</summary>
        bool IsComplete { get; }

        /// <summary>text of a line without its line break, empty if it does not exist</summary>
        string GetLine(long index);
    }

    /// <summary>position of a text in a line</summary>
    public class LineMatch
    {
        public LineMatch(long line, int column, int length)
        {
            Line = line;
            Column = column;
            Length = length;
        }

        public long Line { get; }
        public int Column { get; }
        public int Length { get; }
    }

    public static class LineSourceExtensions
    {
        /// <summary>
        /// searches a text line by line
        /// </summary>
        /// <param name="line">line to start with</param>
        /// <param name="column">forward: first possible column, backward: the match has to begin before it</param>
        /// <param name="lineChanged">called sometimes with the current line</param>
        /// <returns>null if it was not found until the end or beginning</returns>
        public static LineMatch? Find(this ILineSource source, string text, bool matchCase, long line, int column, bool forward,
                                      CancellationToken token = default, Action<long>? lineChanged = null)
        {
            const int reportInterval = 4096;
            if (text.Length == 0)
                return null;
            StringComparison comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            bool isFirst = true;
            for (long i = line; i >= 0; i += forward ? 1 : -1)
            {
                token.ThrowIfCancellationRequested();
                // the lines behind may still be counted
                while (i >= source.Count && !source.IsComplete)
                {
                    token.ThrowIfCancellationRequested();
                    Thread.Sleep(10);
                }
                if (i >= source.Count)
                    return null;
                if (i % reportInterval == 0)
                    lineChanged?.Invoke(i);
                string content = source.GetLine(i);
                int found;
                if (forward)
                    found = isFirst ? column < content.Length ? content.IndexOf(text, Math.Max(0, column), comparison) : -1 : content.IndexOf(text, comparison);
                else
                {
                    // the match begins before the column
                    int end = isFirst ? Math.Min(content.Length, column + text.Length - 1) : content.Length;
                    found = end >= text.Length ? content.Substring(0, end).LastIndexOf(text, comparison) : -1;
                }
                if (found >= 0)
                    return new LineMatch(i, found, text.Length);
                isFirst = false;
            }
            return null;
        }
    }
}
