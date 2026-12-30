using System;
using System.IO;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// Content of a file in a ZIP archive. .NET does not notice damaged content: here the length and the checksum are verified
    /// at the end.
    /// </summary>
    internal sealed class ZipEntryStream : Stream
    {
        private static readonly uint[] s_Table = CreateTable();
        private readonly Stream m_Stream;
        private readonly FileSystemEntry m_Entry;
        private readonly uint? m_Crc;
        private readonly Action<bool> m_Closed;
        private uint m_Current = uint.MaxValue;
        private long m_Position;
        private bool m_Failed;
        private bool m_Disposed;

        /// <param name="closed">called once, true if the archive can be used again</param>
        public ZipEntryStream(Stream stream, FileSystemEntry entry, uint? crc, Action<bool> closed)
        {
            m_Stream = stream;
            m_Entry = entry;
            m_Crc = crc;
            m_Closed = closed;
        }

        private static uint[] CreateTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint value = i;
                for (int bit = 0; bit < 8; bit++)
                    value = (value & 1) != 0 ? value >> 1 ^ 0xEDB88320 : value >> 1;
                table[i] = value;
            }
            return table;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
                return 0;
            int read;
            try
            {
                read = m_Stream.Read(buffer, offset, count);
            }
            catch (InvalidDataException ex)
            {
                throw Damaged(ex);
            }
            m_Position += read;
            // an archive could pretend to be small and fill the drive
            if (m_Position > m_Entry.Length || read == 0 && m_Position < m_Entry.Length)
                throw Damaged(null);
            if (m_Crc == null)
                return read;
            uint current = m_Current;
            for (int i = offset; i < offset + read; i++)
                current = current >> 8 ^ s_Table[(byte)(current ^ buffer[i])];
            m_Current = current;
            if (read == 0 && ~current != m_Crc)
                throw Damaged(null);
            return read;
        }

        private IOException Damaged(Exception? ex)
        {
            m_Failed = true;
            return new IOException($"{m_Entry.FullPath} is damaged or encrypted", ex);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !m_Disposed)
            {
                m_Disposed = true;
                m_Stream.Dispose();
                m_Closed(!m_Failed);
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => !m_Disposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => m_Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
