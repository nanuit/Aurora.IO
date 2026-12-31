# Aurora.IO

Classes for files, texts, streams, named pipes and serial ports.

```
dotnet add package Aurora.IO
```

Targets: .NET Framework 4.8 and .NET 6 to 10. License: GPL-3.0-or-later.

## Contents

- [Overview](#overview)
- [Platforms](#platforms)
- [File system](#file-system)
  - [Listing and changing files](#listing-and-changing-files)
  - [Copy, move and delete](#copy-move-and-delete)
  - [Recycle bin](#recycle-bin)
  - [File name masks](#file-name-masks)
  - [Searching files](#searching-files)
  - [Finding duplicates](#finding-duplicates)
  - [Renaming several files](#renaming-several-files)
  - [Comparing directories](#comparing-directories)
  - [ZIP archives](#zip-archives)
  - [Context menu of the Explorer](#context-menu-of-the-explorer)
- [Texts of any size](#texts-of-any-size)
- [Directories and paths](#directories-and-paths)
- [Streams](#streams)
- [Named pipes](#named-pipes)
- [Serial port](#serial-port)
- [Extended file properties](#extended-file-properties)
- [Threads and errors](#threads-and-errors)
- [Known limitations](#known-limitations)

## Overview

| Namespace | Class | Purpose |
|---|---|---|
| `Aurora.IO.FileSystem` | `IFileSystem`, `LocalFileSystem` | access to files, independent of their location |
| | `FileSystemEntry`, `FileSystemRoot` | a file or directory, a drive |
| | `FileOperation` | copies, moves and deletes with progress, questions, pause and cancellation |
| | `RecycleBin` | moves files to the recycle bin, never deletes permanently |
| | `WildcardPattern` | file name masks like `*.cs;*.txt\|*.bak` |
| | `FileSearch` | finds files by name, content, size, time and attributes |
| | `DuplicateFinder` | finds files with the same name, size or content |
| | `RenameRules`, `MultiRename` | renames several files with placeholders |
| | `DirectoryComparer` | finds the differences of two directories |
| | `ZipFileSystem`, `ZipCreator` | shows ZIP archives as directories, creates new ones |
| | `IFileOperation` | common interface of `FileOperation` and `ZipCreator` |
| | `ShellContextMenu` | context menu of the Windows Explorer |
| `Aurora.IO.Text` | `ILineSource`, `IndexedTextFile`, `HexFile` | lines of files of any size as text or hexadecimal |
| | `TextFormat` | recognizes the encoding of a text |
| `Aurora.IO` | `Directory`, `PathLinuxed` | creates missing directories, paths with slashes |
| | `StreamExtensions` | reads and writes numbers and texts in streams |
| | `Serial`, `SerialPortExtensions` | serial port with events for received lines |
| | `ExtFileInfo` | properties of the Windows Explorer (.NET Framework only) |
| `Aurora.IO.NamedPipe` | `Server<T>`, `Client<T>` | sends objects to another process |

`Aurora.IO.Directory` has the same name as `System.IO.Directory`. If both namespaces are used, write the full name or an alias:

```csharp
using AuroraDirectory = Aurora.IO.Directory;
```

## Platforms

| Class | Windows | Linux, macOS | Android |
|---|---|---|---|
| file system, search, duplicates, renaming, texts, streams, paths | yes | yes | yes |
| `RecycleBin` | yes | with the program `gio` (GLib) | no |
| `ShellContextMenu` | yes | no | no |
| `Server<T>` | yes | no, it uses the message mode of Windows | no |
| `Serial` | yes | where `System.IO.Ports` is supported | no |
| `ExtFileInfo` | .NET Framework 4.8 only | no | no |

`RecycleBin.IsSupported` and `ShellContextMenu.IsSupported` tell if they can be used. The file system classes are tested on Windows;
the parts for other systems are not covered by automatic tests yet.

## File system

All classes work with the interface `IFileSystem`. `LocalFileSystem` is the implementation for the drives and network paths of the
operating system, `ZipFileSystem` adds ZIP archives. Other implementations can offer servers to the same classes.

### Listing and changing files

```csharp
IFileSystem fileSystem = new LocalFileSystem();

foreach (FileSystemRoot root in fileSystem.GetRoots())
    Console.WriteLine($"{root.Name} {root.Label}: {root.FreeSpace} of {root.TotalSize} bytes free");

foreach (FileSystemEntry entry in fileSystem.List(@"C:\Data"))
    Console.WriteLine($"{entry.Name} {(entry.IsDirectory ? "<DIR>" : entry.Length.ToString())} {entry.LastWriteTimeUtc:u}");

FileSystemEntry? file = fileSystem.GetEntry(@"C:\Data\report.txt");   // null if it does not exist
```

`FileSystemEntry` is a snapshot, it does not change with the file:

| Property | Meaning |
|---|---|
| `Name`, `FullPath` | name and absolute path |
| `IsDirectory` | also true for a link to a directory |
| `Length` | bytes, 0 for directories |
| `LastWriteTimeUtc`, `Attributes` | time of the last change and attributes |
| `IsReadOnly`, `IsHidden`, `IsSystem` | single attributes |
| `IsLink` | symbolic link, junction or mount point: the content belongs to another location. Cloud files (OneDrive) are no links |

`FileSystemRoot` has `Path`, `Name` (`C:`), `Label`, `TotalSize` and `FreeSpace`. On Unix only mount points of interest to a user are
listed, not `/proc` and the like.

Members of `IFileSystem`. Paths are absolute, problems are reported with the exceptions of `System.IO`:

| Member | Meaning |
|---|---|
| `IsCaseSensitive` | upper and lower case names are different files |
| `GetRoots()` | drives or mount points that are ready |
| `List(path, token)` | content of a directory in no particular order |
| `GetEntry(path)` | a file, directory or link; null if it does not exist |
| `GetParent(path)`, `GetName(path)`, `Combine(directory, name)` | parts of paths; the parent of a root is null |
| `GetRealPath(path)` | path without links, to recognize the same location behind different paths |
| `IsSameVolume(directory1, directory2)` | files can be moved between them without copying |
| `CreateDirectory(path)` | also creates missing parents |
| `CopyDirectoryLink(source, target)` | creates the same link at another location (not in .NET Framework) |
| `DeleteFile(path)` | deletes a file or a link to a file |
| `DeleteDirectory(path)` | deletes an empty directory or a link, never the content |
| `Move(source, target, overwrite)` | moves or renames within a volume |
| `OpenRead(path)`, `CreateFile(path)` | streams; `CreateFile` fails if the file exists. Depending on the file system the stream can only be read forward |
| `SetMetadata(path, source)` | transfers time, attributes and, on Unix from .NET 7 on, the access rights |
| `ClearReadOnly(path)` | removes the read only attribute |

A file system can also implement `ISizedFileSystem`. Its `CreateFile(path, length)` gets the size before the content, for example to send it with
HTTP; `FileOperation` uses it if it is there. If fewer bytes were written when the stream is closed, the file is given up.

### Copy, move and delete

`FileOperation` processes files and complete directories. `Run` works on the calling thread, start it in the background:

```csharp
IFileSystem fileSystem = new LocalFileSystem();
using CancellationTokenSource cancellation = new();

FileOperation copy = new(FileOperationType.Copy, fileSystem, fileSystem,
                         [new FileOperationItem(@"C:\Data\photos", @"D:\Backup\photos")])
                     {
                         ProgressChanged = p => Console.WriteLine($"{p.Fraction:P0} {p.CurrentFile}"),
                         Ask = question => question.Kind switch
                                           {
                                               FileQuestionKind.TargetExists => new FileAnswer(FileAnswerKind.OverwriteOlder, forAll: true),
                                               _ => new FileAnswer(FileAnswerKind.Skip)
                                           }
                     };
FileOperationResult result = await Task.Run(() => copy.Run(cancellation.Token));
if (!result.IsComplete)
    Console.WriteLine($"{result.Skipped} skipped, {result.Errors.Count} errors");
```

The target of a `FileOperationItem` is the new full name, not the directory the file is placed in. Missing directories are created.
Files are deleted with:

```csharp
FileOperationResult deleted = FileOperation.Delete(new LocalFileSystem(), [@"C:\Data\old"]).Run();
```

**What it guarantees**

- A file is written under a temporary name (`….part`) first. If the copy is cancelled or fails, an existing target file is unchanged
  and the temporary file is removed.
- When files are moved to another volume, the source is only deleted after its copy is complete.
- Nothing is overwritten without an answer: without `Ask` existing files are skipped.
- Links to directories are never followed. Deleting a directory does not touch what is behind a link in it.
- A directory cannot be copied into itself, also not through a link or junction.
- Existing directories are merged. A source directory stays if something in it was skipped.
- Times and attributes are kept.

**Questions.** `Ask` is called on the thread of `Run` and may block until the user has decided. `FileQuestion` has the `Kind`, the
`Path` and, depending on the kind, the `Source`, `Target` and `Error`.

| `FileQuestionKind` | Situation | Useful answers |
|---|---|---|
| `TargetExists` | the target file exists | `Overwrite`, `OverwriteOlder`, `Rename`, `Skip`, `Cancel` |
| `ReadOnly` | a read only file would be overwritten or deleted | `Overwrite`, `Skip`, `Cancel` |
| `Error` | something failed | `Retry`, `Skip`, `Cancel` |

| `FileAnswerKind` | Effect |
|---|---|
| `Skip` | leaves the file out |
| `Overwrite` | replaces the file, also if it is read only |
| `OverwriteOlder` | replaces the existing file if it is older, otherwise skips |
| `Rename` | keeps both, the new file gets a free name like `photo (2).jpg` |
| `Retry` | tries it again |
| `Cancel` | ends the operation |

`ForAll` uses the answer for all further questions of the same kind; it has no effect together with `Retry`.

**Progress.** `ProgressChanged` is called at most about ten times per second with a `FileOperationProgress`: `CurrentFile`, `BytesDone`, `BytesTotal`, `FilesDone`,
`FilesTotal` and `Fraction` (0 to 1). `Pause()` and `Resume()` can be called from any thread, `IsPaused` shows the state. A paused
operation can also be cancelled. `Type` is the kind of the operation.

**Result.** `Cancelled`, `FilesDone`, `Skipped`, `Errors` and `IsComplete` (nothing was cancelled, skipped or failed). What was finished
before a cancellation stays.

### Recycle bin

```csharp
if (RecycleBin.IsSupported)
{
    RecycleResult result = RecycleBin.Delete([@"C:\Data\old.txt", @"\\server\share\old.txt"]);
    foreach (string path in result.NotRecyclable)
        Console.WriteLine($"{path} still exists: there is no recycle bin");
    foreach (string error in result.Errors)
        Console.WriteLine(error);
}
```

**Nothing is ever deleted permanently.** Network drives and USB sticks usually have no recycle bin, and Windows would delete the files
there without a question. `RecycleBin` prevents this: such files stay where they are and are listed in `NotRecyclable`. Ask the user and
delete them with `FileOperation.Delete` if this is wanted.

In Linux the trash of the desktop is used (KDE, GNOME) with the program `gio` of GLib. `IsSupported` is false if it is not installed.

A file that cannot be deleted, for example because another program uses it, is listed in `Errors`. The other files are deleted anyway.

### File name masks

```csharp
WildcardPattern pattern = new("*.cs;*.txt|*.g.cs");
bool isMatch = pattern.IsMatch("Program.cs");      // true
bool isExcluded = pattern.IsMatch("View.g.cs");    // false
```

| Mask | Meaning |
|---|---|
| `*`, `?` | any characters, one character |
| `a;b` | one of the masks |
| `a\|b` | everything after `\|` is excluded |
| `*.*` | all names, also without extension |
| empty | all names |

The case is ignored, `new WildcardPattern(mask, ignoreCase: false)` changes this.

### Searching files

```csharp
FileSearch search = new(new LocalFileSystem(), new FileSearchOptions
                                               {
                                                   Directory = @"C:\Source",
                                                   Pattern = "*.cs|*.g.cs",
                                                   Text = "TODO",
                                                   ExcludedDirectories = "bin;obj;.git",
                                                   ModifiedAfterUtc = DateTime.UtcNow.AddDays(-7)
                                               })
                    {
                        Found = entry => Console.WriteLine(entry.FullPath),
                        DirectoryChanged = directory => Console.Title = directory
                    };
FileSearchResult result = search.Run();
Console.WriteLine($"{result.Found} found in {result.DirectoriesSearched} directories, {result.Errors.Count} could not be read");
```

| Option | Default | Meaning |
|---|---|---|
| `Directory` | | directory to search |
| `Pattern` | all | file name masks; a mask without wildcards matches a part of the name |
| `Text` | | the file has to contain this text; the encoding is recognized, binary files are searched too |
| `MatchCase` | `false` | for `Text` |
| `SubDirectories` | `true` | also search subdirectories |
| `MaxDepth` | all | levels of subdirectories, 0 is only the directory itself |
| `ExcludedDirectories` | | masks of directories that are not searched |
| `OnlyFiles` | `false` | directories are searched, but not found |
| `MinSize`, `MaxSize` | | bytes, both included |
| `ModifiedAfterUtc`, `ModifiedBeforeUtc` | | the first time is included, the second one is not |
| `RequiredAttributes`, `ExcludedAttributes` | | all of the first ones have to be set, none of the second ones |

With `Text`, `MinSize` or `MaxSize` only files are found. Links to directories are not followed. `Found` and `DirectoryChanged` are called
on the thread of `Run`. `Run(token)` can be cancelled, then `Cancelled` is true and the files found so far are valid.

### Finding duplicates

```csharp
IFileSystem fileSystem = new LocalFileSystem();
List<FileSystemEntry> files = [];
new FileSearch(fileSystem, new FileSearchOptions { Directory = @"C:\Photos", OnlyFiles = true }) { Found = files.Add }.Run();

DuplicateFinder finder = new(fileSystem) { Progress = bytes => Console.Title = $"{bytes} bytes read" };
DuplicateResult result = finder.Find(files, DuplicateCriteria.Content);
foreach (IReadOnlyList<FileSystemEntry> group in result.Groups)
    Console.WriteLine($"{group.Count} files, {DuplicateFinder.GetWastedSpace(group)} bytes could be saved: {string.Join(", ", group)}");
```

`DuplicateCriteria` can be combined: `Name`, `Size` and `Content`. With `None` an `ArgumentException` is thrown.

- `Content` compares the bytes (SHA-256). Only files of the same size are read: first the beginning, then the files that are still equal.
  Empty files are left out.
- Files that only have the same `Name` or `Size` can be different. Do not delete them without looking.
- The groups with the most wasted space come first. `GetWastedSpace` is the size of all files except the largest one.
- `Errors` lists files that could not be read. A cancellation throws an `OperationCanceledException`.

### Renaming several files

`RenameRules` creates the new names, `MultiRename` checks and renames:

```csharp
IFileSystem fileSystem = new LocalFileSystem();
RenameRules rules = new() { NameMask = "holiday [Y]-[M]-[D] [C:3]", Search = "holiday", Replace = "Italy" };

IReadOnlyList<FileSystemEntry> all = fileSystem.List(@"C:\Photos");
List<RenameItem> items = all.Where(f => !f.IsDirectory).OrderBy(f => f.Name)
                            .Select((f, index) => new RenameItem(f, rules.Apply(f, index))).ToList();

MultiRename rename = new(fileSystem);
rename.Check(items, all.Select(f => f.Name));
if (items.All(i => i.Problem == null))
{
    RenameResult result = rename.Execute(items);
    foreach (KeyValuePair<string, string> file in result.Renamed)
        Console.WriteLine($"{file.Key} -> {file.Value}");
}
```

| Placeholder | Meaning |
|---|---|
| `[N]`, `[E]`, `[P]` | name, extension, name of the directory |
| `[N3]`, `[N2-5]`, `[N2-]`, `[N-3-]` | character 3, characters 2 to 5, from character 2 on, the last 3 characters; also for `E` and `P` |
| `[C]` | counter with `CounterStart`, `CounterStep` and `CounterDigits` |
| `[C10+5:3]` | counter from 10 in steps of 5 with 3 digits; each part can be left out |
| `[Y]` `[y]` `[M]` `[D]` `[h]` `[m]` `[s]` | time of the last change: year with 4 or 2 digits, month, day, hour, minute, second; also together: `[YMD]` |
| `[[]`, `[]]` | the brackets themselves |

- `ExtensionMask` is the mask of the extension, it is ignored for directories. Names like `.gitignore` have no extension.
- `Search` and `Replace` are applied to the complete new name, afterwards `Case` (`NameCase`: `Unchanged`, `Lower`, `Upper`, `First`,
  `Words`). With `UseRegex` groups can be used: `$1`. `MatchCase` is for `Search`.
- `Apply` throws a `FormatException` for a wrong mask or regular expression.
- A `RenameItem` is a file (`Entry`) with its `NewName`.
- `Check` sets `Problem` for names that are empty, not allowed, used twice or already exist. The second parameter has the names of all
  files of the directory.
- `Execute` renames the items that are changed (`IsChanged`) and have no problem. Names can be exchanged (`a` to `b` and `b` to `a`), then
  temporary names are used in between. Nothing is overwritten. `Renamed` has the old and new paths, which is enough to undo it.

All files have to be in the same directory.

### Comparing directories

```csharp
IFileSystem fileSystem = new LocalFileSystem();
DirectoryComparer comparer = new(fileSystem, fileSystem, new DirectoryCompareOptions { ExcludedDirectories = "bin;obj;.git" })
{
    Found = d =>
    {
        if (d.Kind != DifferenceKind.Equal)
            Console.WriteLine($"{d.RelativePath}: {d.Kind}, {d.Left?.Length} / {d.Right?.Length} bytes");
    }
};
DirectoryCompareResult result = comparer.Run(@"C:\Data", @"E:\Backup");
Console.WriteLine($"{result.DirectoriesCompared} directories compared, {result.Errors.Count} errors");
```

Both sides can be on different file systems. Nothing is changed.

| `DifferenceKind` | Meaning |
|---|---|
| `Equal` | same size and time, or same content |
| `LeftOnly`, `RightOnly` | exists only on this side |
| `LeftNewer`, `RightNewer` | different, this side was changed later |
| `Different` | different with the same time, or a file on one side and a directory on the other one |

| Option | Default | Meaning |
|---|---|---|
| `SubDirectories` | `true` | also compares the directories below |
| `Pattern` | all | [file name masks](#file-name-masks); with a mask directories are not reported, only files |
| `ExcludedDirectories` | none | masks of directories that are left out |
| `CompareContent` | `false` | compares the bytes of files with the same size, their time does not matter |
| `IgnoreTime` | `false` | files with the same size are equal |
| `TimeTolerance` | 2 seconds | FAT drives (USB sticks) store the time in steps of 2 seconds |

- `Found` is called for each `DirectoryDifference`, also for equal files, but not for equal directories. `IsDirectory` is set for directories.
- A directory that exists only on one side is reported, and also everything in it.
- `DirectoryChanged` has the relative path of the directory that is compared now.
- Without `CompareContent` a changed file with the same size and time is not recognized.
- `Errors` lists what could not be read. It is not part of the differences, because nothing is known about it: check `Errors` before you
  delete or copy something because of the result.
- After a cancellation `Cancelled` is set and the result is incomplete.
- Links to directories are not followed. Upper and lower case only matter if both file systems distinguish them.

### ZIP archives

`ZipFileSystem` shows archives of another file system as directories. All other classes work with it too: copying, searching, comparing.

```csharp
ZipFileSystem fileSystem = new(new LocalFileSystem());
foreach (FileSystemEntry entry in fileSystem.List(@"C:\Data\photos.zip"))
    Console.WriteLine($"{entry.Name} {entry.Length}");

// copies a directory out of the archive
FileOperationResult result = new FileOperation(FileOperationType.Copy, fileSystem, fileSystem,
                                               [new FileOperationItem(@"C:\Data\photos.zip\2026", @"C:\Data\2026")]).Run();
```

- The archive itself is still a file: `GetEntry("photos.zip")` returns a file, but `List` shows its content. A directory with the name
  `photos.zip` is a normal directory.
- `Extensions` are the extensions of files that are archives, by default only `.zip`. `IsArchiveName(name)` checks a name.
- `GetArchive(directory)` is the archive of a directory, also for the archive itself; null for other directories. `IsInArchive(path)` is
  false for the archive itself.
- **Archives can only be read.** Changes throw a `NotSupportedException`.
- **Names are made safe.** Archives can contain names like `..\..\file` or `C:\file`. They stay below the target directory: `..` becomes `__`,
  characters that are not allowed become `_`. Names that are used twice get a number.
- The length and (not in .NET Framework) the checksum are verified at the end of each file. A damaged file throws an `IOException`.
- Names without the mark for UTF-8 are read as UTF-8 if possible, otherwise with the code page of DOS.
- In Windows, files copied out of an archive from the internet are marked as files from the internet too (not in .NET Framework).
- The streams of `OpenRead` can only be read from the beginning to the end. An archive stays open for a moment (0.3 seconds) after it was read.

`ZipCreator` packs files and directories into a new archive:

```csharp
IFileSystem fileSystem = new LocalFileSystem();
ZipCreator creator = new(fileSystem, [@"C:\Data\photos", @"C:\Data\report.txt"], fileSystem, @"C:\Data\backup.zip")
{
    ProgressChanged = p => Console.WriteLine($"{p.Fraction:P0} {p.CurrentFile}")
};
FileOperationResult result = creator.Run();
foreach (string error in result.Errors)
    Console.WriteLine(error);
```

- `Archive` is written under a temporary name first. If it fails or is cancelled, no incomplete archive is left and an existing one is
  unchanged.
- An existing archive is an error, with `Overwrite` it is replaced completely. Files cannot be added to an archive.
- `Level` is the compression level.
- Files that cannot be opened are left out and listed in `Errors`; `Ask` can decide `Retry`, `Skip` or `Cancel`. If reading fails in the middle
  of a file, no archive is created.
- Links to directories are not followed, they are listed in `Errors`.
- The first and the last possible time in an archive are 1980 and 2107, the accuracy is 2 seconds.

`FileOperation` and `ZipCreator` have the common interface `IFileOperation` with `Ask`, `ProgressChanged`, `Pause()`, `Resume()`, `IsPaused` and
`Run()`.

### Context menu of the Explorer

The complete menu with the commands of other programs. Use it in the thread of the user interface (STA):

```csharp
void ShowMenu(IntPtr window, int x, int y)
{
    if (!ShellContextMenu.IsSupported)
        return;
    ShellContextMenu.SetDarkMode(true);
    using ShellContextMenu menu = ShellContextMenu.ForFiles([@"C:\Data\report.txt"]);
    string? command = menu.Show(window, x, y);
    if (command == "rename")
        Console.WriteLine("the program has to edit the name itself");
}
```

- `ForFiles(paths, extended)` is the menu for files of one directory, `ForDirectory(directory, extended)` the one for its free space
  (paste, new). `extended` adds the commands the Explorer only shows with the shift key.
- `Show` returns when the menu is closed. The result is the language independent name of the command, for example `copy`; null if there was
  none and empty if the command has no name. The command is already executed, except `rename`.
- `x` and `y` are pixels on the screen, `window` is the handle of a window of the same thread.
- `GetVerbs()` lists the names of the commands without showing the menu.
- `SetDarkMode(isDark)` is valid for all menus of the process. Windows has no documented function for it; the result is false if it is not
  available (before Windows 10 1903).

## Texts of any size

`IndexedTextFile` and `HexFile` implement `ILineSource`: the lines are read when they are needed, so files of many gigabytes can be shown.

```csharp
string path = @"C:\Logs\large.log";
byte[] beginning = new byte[64 * 1024];
TextFormat format;
using (FileStream stream = File.OpenRead(path))
{
    int count = stream.Read(beginning, 0, beginning.Length);
    format = TextFormat.Detect(beginning, count, isTruncated: stream.Length > count);
}

using ILineSource lines = format.IsBinary ? new HexFile(() => File.OpenRead(path)) : new IndexedTextFile(() => File.OpenRead(path), format);
if (lines is IndexedTextFile text)
    text.Scan();                                  // counts the lines, usually in the background
Console.WriteLine($"{lines.Count} lines, the last one: {lines.GetLine(lines.Count - 1)}");

LineMatch? match = lines.Find("error", matchCase: false, line: 0, column: 0, forward: true);
if (match != null)
    Console.WriteLine($"line {match.Line}, column {match.Column}, {match.Length} characters");
```

**`ILineSource`**: `Count` is the number of lines known so far, `IsComplete` is false as long as it is growing, `GetLine(index)` returns the
line without its line break and an empty text if it does not exist. Indexes begin with 0.

**`IndexedTextFile`** keeps only the position of every 128th line. The function that opens the file is called twice, for scanning and for
reading; the streams have to be seekable.

- `Scan(token)` counts the lines and is called once. The lines found so far can be used meanwhile, `ScannedBytes` shows the progress.
- Lines longer than `MaxLineBytes` (8192) are divided, but never inside a character.
- UTF-8, UTF-16 and all encodings with one byte per character are supported.

**`HexFile`** shows `BytesPerLine` (16) bytes per line:

```
00000000  4D 5A 90 00 03 00 00 00  04 00 00 00 FF FF 00 00  MZ..............
```

`GetColumn(byteIndex)` is the column of a byte in its line, `Length` the size of the file. `Find(pattern, offset, token, offsetChanged)`
searches bytes and returns their offset or -1.

**`TextFormat`** has the `Encoding`, the `PreambleLength` (byte order mark) and `IsBinary`. `Detect` recognizes byte order marks and UTF-8,
everything else is Windows-1252 (`TextFormat.Ansi`). A file with zero bytes and without a byte order mark is binary.
`TextFormat.GetCodePage(850)` returns encodings .NET does not know by default.

**`Find`** (`LineSourceExtensions`) searches line by line in both directions. Forward, `column` is the first possible column; backward, the
match has to begin before it. If the lines are still being counted, it waits for them.

## Directories and paths

```csharp
Aurora.IO.Directory.EnsureDirectory(@"C:\Data\logs");              // true if it had to be created
Aurora.IO.Directory.EnsureFileDirectory(@"C:\Data\logs\today.log"); // the directory of a file
string logs = Aurora.IO.Directory.EnsureSubDirectory(@"C:\Data", "logs");   // C:\Data\logs

string path = PathLinuxed.Combine(@"C:\Data", "logs", "today.log");   // C:/Data/logs/today.log
string? directory = PathLinuxed.GetDirectoryName(path);               // C:/Data/logs
```

- `EnsureFileDirectory` throws an `ArgumentNullException` if the path has no directory, for example `C:\`.
- `EnsureSubDirectory` does not append the subdirectory if the directory already is this subdirectory:
  `EnsureSubDirectory(@"C:\Data\logs", "logs")` returns `C:\Data\logs`. The case is ignored.
- `PathLinuxed.Combine` takes two to four parts. `GetDirectoryName` returns null for a root.

## Streams

Extension methods of `StreamExtensions`. Numbers are stored with the highest byte first (big endian):

```csharp
using MemoryStream stream = new();
stream.WriteUint(0x010203, 3);              // 01 02 03
stream.Position = 0;
uint number = stream.ReadUint(3);           // 0x010203
```

| Method | Result |
|---|---|
| `ReadUint(bytes)`, `GetUintFromStream(bytes)` | number of 1 to 4 bytes |
| `WriteUint(value, bytes)` | writes the lowest 1 to 4 bytes of a number |
| `ReadByteArray(bytes)`, `GetByteArrayFromStream(bytes)` | bytes |
| `ReadString(bytes, encoding)` | text, by default with `Encoding.Default` |
| `GetStringFromStream(bytes)` | text with `Encoding.Default` |
| `ReadBase64(bytes)` | bytes as Base64 text |

More than 4 bytes for a number throw an `ArgumentException`. If there are fewer bytes than requested, an `Exception` is thrown. The bytes
are read with a single call: network streams can return fewer bytes although more will follow.

## Named pipes

Sends objects to another process on the same computer. The objects are transferred as JSON.

```csharp
Server<Message> server = new("my-application");
server.ClientMessageReceived += message => Console.WriteLine(message.Text);
if (!server.Start())
    Console.WriteLine("the pipe is already used, probably by another instance");

Client<Message> client = new("my-application");
if (client.Start())                      // false if there is no server within 100 ms
    client.Send(new Message { Text = "hello" });
client.Stop();

await Task.Delay(500);                   // the message arrives in the background
server.Stop();

public class Message
{
    public string Text { get; set; } = string.Empty;
}
```

- **One message per connection:** the server closes the connection after each message. Create a new `Client<T>` for the next one, a second
  `Send` throws an `IOException`.
- `Server.Start()` returns false if the server is already running or another process uses the pipe. This can be used to allow only one
  instance of a program.
- `ClientMessageReceived` is raised on a background thread. `IsRunning` shows if the server is waiting for messages.
- `Server.Stop()` releases the pipe, the server can be started again. It returns false if a message is still being processed; then the
  server ends when the handler returns.
- A message that was sent immediately before `Server.Stop()` can be lost.
- The default value of the type (`null`, `0`) is not reported.
- `new Client<T>(pipeName, pipeServer)` connects to another computer.

## Serial port

```csharp
using Serial serial = new();
serial.LinesReceived += line => Console.WriteLine($"received: {line}");
serial.Error += text => Console.WriteLine($"error: {text}");
serial.ConnectionEstablished += (port, baudRate) => Console.WriteLine($"{port} is open with {baudRate} baud");

if (await serial.Open("COM3", 115200))
    serial.SendData("status");           // the line separators are appended
```

| Member | Meaning |
|---|---|
| `Open(port, baudrate)` | opens the port with 8 data bits, no parity and one stop bit; false and `Error` if it fails |
| `Open(port, baudrate, parity, dataBits, stopBits)` | with other parameters |
| `SendData(text)` | sends the text and all characters of `LineSeparator` in the background; reports with `DataSent` or `Error` |
| `Close()` | closes the port; false if it is already closed |
| `Connected`, `LastConnectedPort` | state and name of the port |
| `LineSeparator` | characters that end a line, by default `\r` and `\n`. If it is empty, `LinesReceived` gets the data as it arrives |
| `LineTimeout` | milliseconds to collect data if there is no `LineSeparator`, by default 200 |
| `SerialPort` | the port of .NET, null until it was opened |

| Event | Raised |
|---|---|
| `LinesReceived` | for each complete line, empty lines are left out |
| `DataReceived` | for all received bytes as they arrive, also if they are no text |
| `DataSent` | after a text was sent |
| `ConnectionEstablished`, `ConnectionLost` | after the port was opened or closed |
| `Error` | with the message of a problem, also of an exception in one of the handlers |

The events are raised on background threads.

**All instances share one port.** Two ports cannot be used at the same time. `Dispose` ends the receiver and closes the port if this
instance opened it.

`SerialPortExtensions` adds `ReadAsync` to `System.IO.Ports.SerialPort`: with a buffer, offset and count, with a buffer and offset (until no
data is waiting) and with a count (returns the bytes).

## Extended file properties

Only for .NET Framework 4.8. `ExtFileInfo.GetExtendedFileInfo(path)` returns the properties the Windows Explorer shows, for example the
camera of a photo. Each one has `PropertyName`, `PropertyKey`, `PropertyValue` and `PropertyValueAsString`.

## Threads and errors

- The methods of the file system classes block. Call them from a background thread in programs with a user interface.
- Callbacks (`Ask`, `ProgressChanged`, `Found`, `DirectoryChanged`, `Progress`) run on the thread of the operation, not on the one of the
  user interface.
- An instance of `FileOperation`, `FileSearch`, `DuplicateFinder` or `DirectoryComparer` is for one thread. Only `Pause`, `Resume` and the cancellation can be
  used from others.
- `LocalFileSystem`, `IndexedTextFile` and `HexFile` can be used from several threads.
- Problems with single files do not end an operation. They are part of the result: `Errors`.
- Log messages are written with [NLog](https://nlog-project.org) by `Serial`, `Server<T>`, `Client<T>` and `ExtFileInfo`. The received and sent data can be part
  of them.

## Known limitations

- `ZipFileSystem` cannot read encrypted files and does not open archives in archives. Symbolic links in an archive are shown as files, access
  rights of Unix are not transferred when files are copied out of it.
- Alternate data streams of NTFS, for example the mark of files from the internet, are not copied.
- `CopyDirectoryLink` may need special rights in Windows, because it creates symbolic links.
- A search text at the border of a divided line (longer than 8192 bytes) is not found by `Find`. `FileSearch` does not have this limit.
- `Serial` decodes received data with `Encoding.Default`; a character of several bytes can be divided between two blocks.
  `DataReceived` has the bytes to decode them in another way.
