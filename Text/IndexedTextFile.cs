using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Aurora.IO.Text
{
    /// <summary>
    /// Lines of a text file of any size. Only the position of every 128th line is kept, the lines are read when they are
    /// needed. <see cref="Scan"/> counts the lines, the ones found so far can be used at the same time.
    /// Very long lines are divided.
    /// </summary>
    public sealed class IndexedTextFile : ILineSource
    {
        /// <summary>longer lines are divided</summary>
        public const int MaxLineBytes = 8192;
        private const int c_LinesPerBlock = 128;
        private const int c_CachedBlocks = 16;
        private const int c_ScanBuffer = 1024 * 1024;

        private readonly Func<Stream> m_Open;
        private readonly Encoding m_Encoding;
        private readonly int m_Preamble;
        private readonly bool m_IsUtf8;
        private readonly bool m_IsUtf16;
        private readonly bool m_IsBigEndian;
        private readonly List<long> m_Blocks = new List<long>();
        // the most recently used block is the last one
        private readonly List<KeyValuePair<long, string[]>> m_Cache = new List<KeyValuePair<long, string[]>>();
        private readonly object m_ReadLock = new object();
        private Stream? m_Stream;
        private long m_Count;
        private long m_ScannedBytes;
        private volatile bool m_IsComplete;
        private volatile bool m_IsDisposed;

        /// <param name="open">opens the file, it is called twice: to scan and to read</param>
        public IndexedTextFile(Func<Stream> open, TextFormat format)
        {
            m_Open = open;
            m_Encoding = format.Encoding;
            m_Preamble = format.PreambleLength;
            m_IsUtf8 = m_Encoding is UTF8Encoding;
            m_IsUtf16 = m_Encoding is UnicodeEncoding;
            m_IsBigEndian = m_IsUtf16 && m_Encoding.CodePage == 1201;
        }

        public long Count => Interlocked.Read(ref m_Count);
        public bool IsComplete => m_IsComplete;
        /// <summary>progress of <see cref="Scan"/> in bytes</summary>
        public long ScannedBytes => Interlocked.Read(ref m_ScannedBytes);

        /// <summary>counts the lines, to be called once in a background thread</summary>
        public void Scan(CancellationToken token = default)
        {
            using (Stream stream = m_Open())
            {
                byte[] buffer = new byte[c_ScanBuffer];
                stream.Position = Math.Min(m_Preamble, stream.Length);
                long bufferOffset = stream.Position;
                int start = 0;
                int end = 0;
                bool isEnd = false;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (m_IsDisposed)
                        return;
                    // the beginning of an incomplete line stays in the buffer
                    if (start > 0)
                    {
                        Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                        bufferOffset += start;
                        end -= start;
                        start = 0;
                    }
                    while (!isEnd && end < buffer.Length)
                    {
                        int read = stream.Read(buffer, end, buffer.Length - end);
                        isEnd = read == 0;
                        end += read;
                    }
                    long count = m_Count;
                    while (start < end && FindEnd(buffer, start, end, isEnd, out int next) >= 0)
                    {
                        if (count % c_LinesPerBlock == 0)
                        {
                            lock (m_Blocks)
                                m_Blocks.Add(bufferOffset + start);
                        }
                        count++;
                        start = next;
                    }
                    Interlocked.Exchange(ref m_Count, count);
                    Interlocked.Exchange(ref m_ScannedBytes, bufferOffset + start);
                    if (isEnd && start >= end)
                        break;
                }
                m_IsComplete = true;
            }
        }

        public string GetLine(long index)
        {
            if (index < 0 || index >= Count)
                return string.Empty;
            long block = index / c_LinesPerBlock;
            int line = (int)(index % c_LinesPerBlock);
            lock (m_ReadLock)
            {
                if (m_IsDisposed)
                    return string.Empty;
                int cached = m_Cache.FindIndex(c => c.Key == block);
                string[] lines;
                if (cached >= 0)
                {
                    lines = m_Cache[cached].Value;
                    m_Cache.RemoveAt(cached);
                }
                else
                {
                    lines = ReadBlock(block);
                    if (m_Cache.Count >= c_CachedBlocks)
                        m_Cache.RemoveAt(0);
                }
                m_Cache.Add(new KeyValuePair<long, string[]>(block, lines));
                // the last block was read before all of its lines were known
                if (line >= lines.Length && lines.Length < c_LinesPerBlock)
                {
                    lines = ReadBlock(block);
                    m_Cache[m_Cache.Count - 1] = new KeyValuePair<long, string[]>(block, lines);
                }
                // the file became shorter
                return line < lines.Length ? lines[line] : string.Empty;
            }
        }

        private string[] ReadBlock(long block)
        {
            long offset;
            lock (m_Blocks)
            {
                if (block >= m_Blocks.Count)
                    return new string[0];
                offset = m_Blocks[(int)block];
            }
            m_Stream ??= m_Open();
            m_Stream.Position = offset;
            List<string> lines = new List<string>(c_LinesPerBlock);
            byte[] buffer = new byte[4 * MaxLineBytes];
            int start = 0;
            int end = 0;
            bool isEnd = false;
            while (lines.Count < c_LinesPerBlock)
            {
                int contentEnd = -1;
                int next = 0;
                if (start < end)
                    contentEnd = FindEnd(buffer, start, end, isEnd, out next);
                if (contentEnd >= 0)
                {
                    lines.Add(m_Encoding.GetString(buffer, start, contentEnd - start));
                    start = next;
                    continue;
                }
                if (isEnd)
                    break;
                Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                end -= start;
                start = 0;
                int read = m_Stream.Read(buffer, end, buffer.Length - end);
                isEnd = read == 0;
                end += read;
            }
            return lines.ToArray();
        }

        /// <summary>finds the end of the line that begins at start</summary>
        /// <param name="next">beginning of the next line</param>
        /// <returns>end of the text, -1 if more data is needed</returns>
        private int FindEnd(byte[] buffer, int start, int end, bool isEnd, out int next)
        {
            int limit = Math.Min(end, start + MaxLineBytes);
            next = -1;
            if (m_IsUtf16)
            {
                int low = m_IsBigEndian ? 1 : 0;
                for (int i = start; i + 1 < limit; i += 2)
                {
                    if (buffer[i + low] != '\n' || buffer[i + 1 - low] != 0)
                        continue;
                    next = i + 2;
                    return i - 2 >= start && buffer[i - 2 + low] == '\r' && buffer[i - 1 - low] == 0 ? i - 2 : i;
                }
            }
            else
            {
                int found = Array.IndexOf(buffer, (byte)'\n', start, limit - start);
                if (found >= 0)
                {
                    next = found + 1;
                    return found > start && buffer[found - 1] == '\r' ? found - 1 : found;
                }
            }
            if (isEnd && end - start <= MaxLineBytes)
            {
                next = end;
                return end;
            }
            // one more byte: it shows if a character would be divided
            if (end - start <= MaxLineBytes)
                return -1;
            int cut = start + MaxLineBytes;
            if (m_IsUtf8)
            {
                int first = cut;
                while (first > cut - 4 && (buffer[first] & 0xC0) == 0x80)
                    first--;
                // otherwise it is no valid UTF-8 anyway
                if ((buffer[first] & 0xC0) != 0x80)
                    cut = first;
            }
            next = cut;
            return cut;
        }

        public void Dispose()
        {
            m_IsDisposed = true;
            lock (m_ReadLock)
            {
                m_Stream?.Dispose();
                m_Stream = null;
                m_Cache.Clear();
            }
        }
    }
}
