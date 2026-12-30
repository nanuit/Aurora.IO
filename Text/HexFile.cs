using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Aurora.IO.Text
{
    /// <summary>
    /// bytes of a file of any size as hexadecimal lines: offset, 16 bytes and their characters
    /// </summary>
    public sealed class HexFile : ILineSource
    {
        public const int BytesPerLine = 16;
        private const int c_BlockSize = 64 * 1024;
        private const string c_Digits = "0123456789ABCDEF";

        private readonly Func<Stream> m_Open;
        private readonly Stream m_Stream;
        private readonly object m_Lock = new object();
        private readonly byte[] m_Buffer = new byte[c_BlockSize];
        private readonly int m_OffsetDigits;
        private long m_Block = -1;
        private int m_BufferLength;
        private bool m_IsDisposed;

        public HexFile(Func<Stream> open)
        {
            m_Open = open;
            m_Stream = open();
            Length = m_Stream.Length;
            m_OffsetDigits = Length > uint.MaxValue ? 12 : 8;
        }

        public long Length { get; }
        public long Count => (Length + BytesPerLine - 1) / BytesPerLine;
        public bool IsComplete => true;

        public string GetLine(long index)
        {
            if (index < 0 || index >= Count)
                return string.Empty;
            StringBuilder line = new StringBuilder(m_OffsetDigits + 70);
            long offset = index * BytesPerLine;
            line.Append(offset.ToString("X" + m_OffsetDigits)).Append("  ");
            lock (m_Lock)
            {
                if (m_IsDisposed)
                    return string.Empty;
                long block = offset / c_BlockSize;
                if (block != m_Block)
                {
                    m_Stream.Position = block * c_BlockSize;
                    m_BufferLength = ReadFully(m_Stream, m_Buffer, 0);
                    m_Block = block;
                }
                int start = (int)(offset % c_BlockSize);
                int count = Math.Max(0, Math.Min(BytesPerLine, m_BufferLength - start));
                for (int i = 0; i < BytesPerLine; i++)
                {
                    if (i < count)
                        line.Append(c_Digits[m_Buffer[start + i] >> 4]).Append(c_Digits[m_Buffer[start + i] & 15]);
                    else
                        line.Append("  ");
                    line.Append(i == 7 ? "  " : " ");
                }
                line.Append(' ');
                for (int i = 0; i < count; i++)
                {
                    byte value = m_Buffer[start + i];
                    line.Append(value >= 0x20 && value < 0x7F ? (char)value : '.');
                }
            }
            return line.ToString();
        }

        /// <summary>position of a byte in its line</summary>
        public int GetColumn(int byteIndex) => m_OffsetDigits + 2 + byteIndex * 3 + (byteIndex > 7 ? 1 : 0);

        /// <summary>
        /// searches bytes
        /// </summary>
        /// <returns>offset, -1 if they were not found</returns>
        public long Find(byte[] pattern, long offset, CancellationToken token = default, Action<long>? offsetChanged = null)
        {
            if (pattern.Length == 0)
                return -1;
            using (Stream stream = m_Open())
            {
                stream.Position = Math.Min(offset, stream.Length);
                byte[] buffer = new byte[Math.Max(1024 * 1024, pattern.Length * 2)];
                long bufferOffset = stream.Position;
                int length = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    offsetChanged?.Invoke(bufferOffset);
                    length = ReadFully(stream, buffer, length);
                    for (int i = 0; i <= length - pattern.Length; i++)
                    {
                        i = Array.IndexOf(buffer, pattern[0], i, length - pattern.Length + 1 - i);
                        if (i < 0)
                            break;
                        int matching = 1;
                        while (matching < pattern.Length && buffer[i + matching] == pattern[matching])
                            matching++;
                        if (matching == pattern.Length)
                            return bufferOffset + i;
                    }
                    if (length < buffer.Length)
                        return -1;
                    // a match may begin at the end of the buffer
                    int rest = pattern.Length - 1;
                    Buffer.BlockCopy(buffer, length - rest, buffer, 0, rest);
                    bufferOffset += length - rest;
                    length = rest;
                }
            }
        }

        private static int ReadFully(Stream stream, byte[] buffer, int start)
        {
            int read;
            while (start < buffer.Length && (read = stream.Read(buffer, start, buffer.Length - start)) > 0)
                start += read;
            return start;
        }

        public void Dispose()
        {
            lock (m_Lock)
            {
                m_IsDisposed = true;
                m_Stream.Dispose();
            }
        }
    }
}
