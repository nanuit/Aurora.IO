using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// Access to files and directories independent of their location. Paths are absolute. Problems are reported with the
    /// exceptions of System.IO. All methods block, they are meant to be called from a background thread.
    /// </summary>
    public interface IFileSystem
    {
        /// <summary>true if upper and lower case names are different files</summary>
        bool IsCaseSensitive { get; }

        /// <summary>drives or mount points that are ready to use</summary>
        IReadOnlyList<FileSystemRoot> GetRoots();

        /// <summary>content of a directory in no particular order</summary>
        IReadOnlyList<FileSystemEntry> List(string path, CancellationToken token = default);

        /// <summary>information about a file, directory or link; null if it does not exist</summary>
        FileSystemEntry? GetEntry(string path);

        /// <summary>null for a root</summary>
        string? GetParent(string path);
        string GetName(string path);
        string Combine(string directory, string name);

        /// <summary>path without links, to recognize the same location behind different paths</summary>
        string GetRealPath(string path);

        /// <summary>true if an entry can be moved between the directories without copying its content</summary>
        bool IsSameVolume(string directory1, string directory2);

        void CreateDirectory(string path);

        /// <summary>recreates the directory link <paramref name="source"/> at another location</summary>
        void CopyDirectoryLink(string source, string target);

        void DeleteFile(string path);

        /// <summary>deletes an empty directory or a link to a directory, never the content</summary>
        void DeleteDirectory(string path);

        /// <summary>moves or renames within a volume</summary>
        /// <param name="overwrite">replace an existing file</param>
        void Move(FileSystemEntry source, string target, bool overwrite);

        /// <summary>depending on the file system the stream can only be read from the beginning to the end</summary>
        Stream OpenRead(string path);

        /// <summary>creates a new file, fails if it exists</summary>
        Stream CreateFile(string path);

        /// <summary>transfers time, attributes and (on Unix) the access rights to an existing file or directory</summary>
        void SetMetadata(string path, FileSystemEntry source);

        void ClearReadOnly(string path);
    }

    /// <summary>
    /// optional part of a file system with folders where a new file must have its final name from the beginning: a program that
    /// synchronizes them would take a temporary file
    /// </summary>
    public interface IDirectFileSystem
    {
        /// <summary>false: a temporary file can be used, as usual</summary>
        bool NeedsFinalName(string path);

        /// <summary>opens a file to write its content; the time of <paramref name="source"/> is transferred too</summary>
        /// <param name="overwrite">replace the content of an existing file</param>
        Stream CreateDirect(string path, FileSystemEntry source, bool overwrite);
    }

    /// <summary>
    /// optional part of a file system that needs the size of a file before its content, for example to send it with HTTP
    /// </summary>
    public interface ISizedFileSystem
    {
        /// <summary>
        /// Creates a new file, fails if it exists. If less than <paramref name="length"/> bytes were written when the stream is
        /// closed, the file is given up.
        /// </summary>
        Stream CreateFile(string path, long length);
    }
}
