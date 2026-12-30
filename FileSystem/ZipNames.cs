using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// Names in ZIP archives without the mark for UTF-8: many programs write UTF-8 anyway, others the code page of DOS.
    /// </summary>
    internal sealed class ZipNameEncoding : Encoding
    {
        private static readonly Encoding s_Utf8 = new UTF8Encoding(false, true);
        private static readonly Encoding s_Dos = GetDosEncoding();

        private static Encoding GetDosEncoding()
        {
            try
            {
                int codePage = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
                // cultures without an own code page
                if (codePage <= 1)
                    codePage = 437;
#if NET6_0_OR_GREATER
                return CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Latin1;
#else
                return GetEncoding(codePage);
#endif
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException)
            {
                return GetEncoding(28591);
            }
        }

        private static Encoding Find(byte[] bytes, int index, int count)
        {
            try
            {
                s_Utf8.GetCharCount(bytes, index, count);
                return s_Utf8;
            }
            catch (DecoderFallbackException)
            {
                return s_Dos;
            }
        }

        public override int GetByteCount(char[] chars, int index, int count) => s_Utf8.GetByteCount(chars, index, count);
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => s_Utf8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
        public override int GetCharCount(byte[] bytes, int index, int count) => Find(bytes, index, count).GetCharCount(bytes, index, count);
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) => Find(bytes, byteIndex, byteCount).GetChars(bytes, byteIndex, byteCount, chars, charIndex);
        public override string GetString(byte[] bytes, int index, int count) => Find(bytes, index, count).GetString(bytes, index, count);
        public override int GetMaxByteCount(int charCount) => s_Utf8.GetMaxByteCount(charCount);
        public override int GetMaxCharCount(int byteCount) => System.Math.Max(s_Utf8.GetMaxCharCount(byteCount), s_Dos.GetMaxCharCount(byteCount));
    }

    /// <summary>
    /// The names in an archive can be anything, also "..\..\file" or "C:\file". The result are names that are safe in a directory.
    /// </summary>
    internal static class ZipNames
    {
        private static readonly bool s_IsWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private static readonly HashSet<string> s_Devices = CreateDevices();

        private static HashSet<string> CreateDevices()
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };
            foreach (char number in "123456789\u00B9\u00B2\u00B3")
            {
                names.Add("COM" + number);
                names.Add("LPT" + number);
            }
            return names;
        }

        /// <summary>the parts of a path in an archive</summary>
        public static List<string> Split(string name)
        {
            List<string> parts = new List<string>();
            // some programs write backslashes
            foreach (string part in name.Split('/', '\\'))
            {
                if (part.Length > 0 && part != ".")
                    parts.Add(MakeSafe(part));
            }
            return parts;
        }

        private static string MakeSafe(string name)
        {
            if (name == "..")
                return "__";
            StringBuilder safe = new StringBuilder(name);
            for (int i = 0; i < safe.Length; i++)
            {
                if (safe[i] < ' ' || s_IsWindows && "<>:\"|?*".IndexOf(safe[i]) >= 0)
                    safe[i] = '_';
            }
            if (!s_IsWindows)
                return safe.ToString();
            // Windows ignores them at the end: another file would be meant
            for (int i = safe.Length - 1; i >= 0 && (safe[i] == '.' || safe[i] == ' '); i--)
                safe[i] = '_';
            string result = safe.ToString();
            return s_Devices.Contains(result.Split('.')[0].TrimEnd(' ')) ? "_" + result : result;
        }

        /// <summary>a name that is not used yet</summary>
        public static string MakeUnique(string name, Func<string, bool> isUsed)
        {
            if (!isUsed(name))
                return name;
            string extension = Path.GetExtension(name);
            string baseName = name.Substring(0, name.Length - extension.Length);
            for (int number = 2;; number++)
            {
                string candidate = $"{baseName} ({number}){extension}";
                if (!isUsed(candidate))
                    return candidate;
            }
        }
    }
}
