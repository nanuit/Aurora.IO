using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// the directories and files of a ZIP archive
    /// </summary>
    internal sealed class ZipIndex
    {
        private const FileAttributes c_Attributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;
        private readonly Dictionary<string, Node> m_Nodes;

        public ZipIndex(FileSystemEntry archive, ZipArchive zip, StringComparer names)
        {
            Archive = archive;
            m_Nodes = new Dictionary<string, Node>(names);
            Node root = new Node(string.Empty) { IsDirectory = true, Time = archive.LastWriteTimeUtc };
            m_Nodes[string.Empty] = root;
            // The names in the archive, they can differ from the shown ones
            Dictionary<string, Node> directories = new Dictionary<string, Node>(names) { [string.Empty] = root };
            for (int number = 0; number < zip.Entries.Count; number++)
            {
                ZipArchiveEntry entry = zip.Entries[number];
                List<string> parts = ZipNames.Split(entry.FullName);
                if (parts.Count == 0)
                    continue;
                bool isDirectory = entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal);
                Node node = root;
                string path = string.Empty;
                for (int i = 0; i < parts.Count - (isDirectory ? 0 : 1); i++)
                {
                    path = path.Length == 0 ? parts[i] : path + "/" + parts[i];
                    if (!directories.TryGetValue(path, out Node? directory))
                    {
                        // directories are not always listed in the archive
                        directory = Add(node, parts[i]);
                        directory.IsDirectory = true;
                        directory.Time = archive.LastWriteTimeUtc;
                        directories[path] = directory;
                    }
                    node = directory;
                }
                if (!isDirectory)
                {
                    node = Add(node, parts[parts.Count - 1]);
                    node.Number = number;
                    node.RawName = entry.FullName;
                    node.Length = entry.Length;
#if NET6_0_OR_GREATER
                    node.Crc = entry.Crc32;
#else
                    node.Crc = null;
#endif
                }
                node.Time = entry.LastWriteTime.UtcDateTime;
                node.Attributes = (FileAttributes)entry.ExternalAttributes & c_Attributes;
            }
            foreach (KeyValuePair<string, Node> pair in m_Nodes)
                pair.Value.CreateEntry(pair.Key.Length == 0 ? archive.FullPath : archive.FullPath + Path.DirectorySeparatorChar + pair.Key);
        }

        /// <summary>the archive at the time it was read</summary>
        public FileSystemEntry Archive { get; }

        private Node Add(Node parent, string name)
        {
            string prefix = parent.Path.Length == 0 ? string.Empty : parent.Path + Path.DirectorySeparatorChar;
            // the same name twice, or names that only differ in characters that are not allowed
            name = ZipNames.MakeUnique(name, n => m_Nodes.ContainsKey(prefix + n));
            Node node = new Node(prefix + name) { Name = name };
            m_Nodes[node.Path] = node;
            parent.Children.Add(node);
            return node;
        }

        /// <param name="path">path in the archive, empty for the archive itself</param>
        public Node? Find(string path) => m_Nodes.TryGetValue(path, out Node? node) ? node : null;

        public bool IsCurrent(FileSystemEntry archive) => IsSame(Archive, archive);

        public static bool IsSame(FileSystemEntry first, FileSystemEntry second)
        {
            return first.FullPath == second.FullPath && first.Length == second.Length && first.LastWriteTimeUtc == second.LastWriteTimeUtc;
        }

        public sealed class Node
        {
            public Node(string path) => Path = path;

            /// <summary>path in the archive</summary>
            public string Path { get; }
            public string Name = string.Empty;
            public bool IsDirectory;
            public DateTime Time;
            public FileAttributes Attributes;
            public long Length;
            /// <summary>position in the archive</summary>
            public int Number = -1;
            public string RawName = string.Empty;
            /// <summary>null if it is not known</summary>
            public uint? Crc;
            public List<Node> Children { get; } = new List<Node>();
            public FileSystemEntry Entry { get; private set; } = null!;

            public void CreateEntry(string fullPath)
            {
                FileAttributes attributes = IsDirectory ? Attributes | FileAttributes.Directory : Attributes == 0 ? FileAttributes.Normal : Attributes;
                Entry = new FileSystemEntry(Name, fullPath, IsDirectory, Length, Time, attributes);
            }

            public IReadOnlyList<FileSystemEntry> List() => Children.Select(c => c.Entry).ToList();
        }
    }
}
