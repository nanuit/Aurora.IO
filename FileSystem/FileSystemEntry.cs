using System;
using System.IO;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// a file or directory of a file system
    /// </summary>
    public class FileSystemEntry
    {
        public FileSystemEntry(string name, string fullPath, bool isDirectory, long length, DateTime lastWriteTimeUtc, FileAttributes attributes, bool isLink = false, int? unixMode = null)
        {
            Name = name;
            FullPath = fullPath;
            IsDirectory = isDirectory;
            Length = length;
            LastWriteTimeUtc = lastWriteTimeUtc;
            Attributes = attributes;
            IsLink = isLink;
            UnixMode = unixMode;
        }

        public string Name { get; }
        public string FullPath { get; }
        public bool IsDirectory { get; }
        /// <summary>size in bytes, 0 for directories</summary>
        public long Length { get; }
        public DateTime LastWriteTimeUtc { get; }
        public FileAttributes Attributes { get; }
        /// <summary>symbolic link, junction or mount point: the content belongs to another location</summary>
        public bool IsLink { get; }
        /// <summary>access rights of Unix like in chmod, for a link the ones of its target; null if they are not known</summary>
        public int? UnixMode { get; }
        public bool IsReadOnly => (Attributes & FileAttributes.ReadOnly) != 0;
        public bool IsHidden => (Attributes & FileAttributes.Hidden) != 0;
        public bool IsSystem => (Attributes & FileAttributes.System) != 0;

        public override string ToString() => FullPath;
    }

    /// <summary>
    /// starting point of a file system: a drive, a mount point or the home directory
    /// </summary>
    public class FileSystemRoot
    {
        public FileSystemRoot(string path, string name, string label, long totalSize, long freeSpace)
        {
            Path = path;
            Name = name;
            Label = label;
            TotalSize = totalSize;
            FreeSpace = freeSpace;
        }

        public string Path { get; }
        /// <summary>short name like "C:"</summary>
        public string Name { get; }
        public string Label { get; }
        public long TotalSize { get; }
        public long FreeSpace { get; }

        public override string ToString() => Name;
    }
}
