using System;
using System.Text;

namespace Aurora.IO.Text
{
    /// <summary>
    /// encoding of a text file
    /// </summary>
    public class TextFormat
    {
        public TextFormat(Encoding encoding, int preambleLength = 0, bool isBinary = false)
        {
            Encoding = encoding;
            PreambleLength = preambleLength;
            IsBinary = isBinary;
        }

        public Encoding Encoding { get; }
        /// <summary>number of bytes before the text (byte order mark)</summary>
        public int PreambleLength { get; }
        /// <summary>contains zero bytes and is probably no text</summary>
        public bool IsBinary { get; }

        /// <summary>Windows-1252: every byte is a character</summary>
        public static Encoding Ansi { get; } = GetCodePage(1252);

        /// <summary>encoding of a code page, also of the ones .NET does not know by default</summary>
        public static Encoding GetCodePage(int codePage)
        {
#if NET6_0_OR_GREATER
            return CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Encoding.GetEncoding(codePage);
#else
            return Encoding.GetEncoding(codePage);
#endif
        }

        /// <summary>
        /// recognizes the encoding with the beginning of a file
        /// </summary>
        /// <param name="isTruncated">the file is longer: a character may be cut at the end</param>
        public static TextFormat Detect(byte[] buffer, int count, bool isTruncated)
        {
            if (count >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                return new TextFormat(new UTF8Encoding(false), 3);
            if (count >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
                return new TextFormat(new UnicodeEncoding(false, false), 2);
            if (count >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF)
                return new TextFormat(new UnicodeEncoding(true, false), 2);
            if (Array.IndexOf(buffer, (byte)0, 0, count) >= 0)
                return new TextFormat(Ansi, 0, true);
            return new TextFormat(IsUtf8(buffer, isTruncated ? GetCompleteLength(buffer, count) : count) ? new UTF8Encoding(false) : Ansi);
        }

        private static bool IsUtf8(byte[] buffer, int count)
        {
            try
            {
                new UTF8Encoding(false, true).GetCharCount(buffer, 0, count);
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static int GetCompleteLength(byte[] buffer, int count)
        {
            int start = count - 1;
            while (start > 0 && count - start < 4 && (buffer[start] & 0xC0) == 0x80)
                start--;
            return start >= 0 && buffer[start] >= 0xC0 ? start : count;
        }
    }
}
