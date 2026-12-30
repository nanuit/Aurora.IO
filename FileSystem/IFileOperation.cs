using System;
using System.Threading;

namespace Aurora.IO.FileSystem
{
    /// <summary>
    /// work with files that can be observed, paused and cancelled
    /// </summary>
    public interface IFileOperation
    {
        /// <summary>called on the thread of <see cref="Run"/> if a decision is needed; without it problems are skipped</summary>
        Func<FileQuestion, FileAnswer>? Ask { get; set; }

        /// <summary>called on the thread of <see cref="Run"/>, a few times per second</summary>
        Action<FileOperationProgress>? ProgressChanged { get; set; }

        bool IsPaused { get; }
        void Pause();
        void Resume();

        /// <summary>does the work on the calling thread</summary>
        FileOperationResult Run(CancellationToken token = default);
    }
}
