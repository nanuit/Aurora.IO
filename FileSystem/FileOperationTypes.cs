using System;
using System.Collections.Generic;

namespace Aurora.IO.FileSystem
{
    public enum FileOperationType
    {
        Copy,
        Move,
        Delete
    }

    /// <summary>
    /// a file or directory to be processed with its new full name
    /// </summary>
    public class FileOperationItem
    {
        public FileOperationItem(string source, string target = "")
        {
            Source = source;
            Target = target;
        }

        public string Source { get; }
        /// <summary>new full name, not used to delete</summary>
        public string Target { get; }
    }

    public enum FileQuestionKind
    {
        /// <summary>the target file exists: Overwrite, OverwriteOlder, Skip, Rename or Cancel</summary>
        TargetExists,
        /// <summary>the file is read only and would be overwritten or deleted: Overwrite, Skip or Cancel</summary>
        ReadOnly,
        /// <summary>something failed: Retry, Skip or Cancel</summary>
        Error
    }

    public class FileQuestion
    {
        public FileQuestion(FileQuestionKind kind, string path, FileSystemEntry? source, FileSystemEntry? target, Exception? error)
        {
            Kind = kind;
            Path = path;
            Source = source;
            Target = target;
            Error = error;
        }

        public FileQuestionKind Kind { get; }
        /// <summary>the affected file</summary>
        public string Path { get; }
        public FileSystemEntry? Source { get; }
        public FileSystemEntry? Target { get; }
        public Exception? Error { get; }
    }

    public enum FileAnswerKind
    {
        Skip,
        /// <summary>also: delete or replace a read only file</summary>
        Overwrite,
        /// <summary>overwrite if the existing file is older, otherwise skip</summary>
        OverwriteOlder,
        /// <summary>keep both files, the new one gets a free name</summary>
        Rename,
        Retry,
        Cancel
    }

    public class FileAnswer
    {
        public FileAnswer(FileAnswerKind kind, bool forAll = false)
        {
            Kind = kind;
            ForAll = forAll;
        }

        public FileAnswerKind Kind { get; }
        /// <summary>use the answer for all further questions of the same kind</summary>
        public bool ForAll { get; }
    }

    public class FileOperationProgress
    {
        public string CurrentFile { get; internal set; } = string.Empty;
        public long BytesDone { get; internal set; }
        public long BytesTotal { get; internal set; }
        public int FilesDone { get; internal set; }
        public int FilesTotal { get; internal set; }

        /// <summary>0 to 1</summary>
        public double Fraction => BytesTotal > 0 ? System.Math.Min(1.0, (double)BytesDone / BytesTotal)
                                  : FilesTotal > 0 ? System.Math.Min(1.0, (double)FilesDone / FilesTotal) : 0;

        internal FileOperationProgress Clone() => (FileOperationProgress)MemberwiseClone();
    }

    public class FileOperationResult
    {
        /// <summary>the user stopped it, everything finished until then stays</summary>
        public bool Cancelled { get; internal set; }
        public int FilesDone { get; internal set; }
        /// <summary>files and directories that were left out</summary>
        public int Skipped { get; internal set; }
        /// <summary>problems that could not be solved, their files were skipped</summary>
        public List<string> Errors { get; } = new List<string>();
        public bool IsComplete => !Cancelled && Skipped == 0 && Errors.Count == 0;
    }
}
