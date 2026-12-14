using System.Diagnostics;
using Trell.IPC.Server;

namespace Trell.Test.IPC.Server;

/// <summary>
/// Deleting a worker's directory must remove links inside it without touching what they point
/// to. Where the platform or account cannot create a kind of link, the test for it returns
/// without checking anything.
/// </summary>
public class DeleteWorkerDirectoryTest : IDisposable {
    readonly string root;
    readonly string worker;
    readonly string outside;
    readonly string outsideFile;

    public DeleteWorkerDirectoryTest() {
        root = Directory.CreateTempSubdirectory("trell_delete_worker_").FullName;
        worker = Path.Join(root, "worker");
        outside = Path.Join(root, "outside");
        Directory.CreateDirectory(Path.Join(worker, "src", "lib"));
        Directory.CreateDirectory(Path.Join(worker, "data"));
        Directory.CreateDirectory(outside);

        WriteReadOnly(Path.Join(worker, "src", "lib", "a.js"));
        WriteReadOnly(Path.Join(worker, "data", "db.sqlite"));
        outsideFile = Path.Join(outside, "keep.txt");
        WriteReadOnly(outsideFile);
    }

    public void Dispose() {
        foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        })) {
            File.SetAttributes(path, FileAttributes.Normal);
        }
        Directory.Delete(root, true);
    }

    static void WriteReadOnly(string path) {
        File.WriteAllText(path, "x");
        File.SetAttributes(path, FileAttributes.ReadOnly);
    }

    static bool TryCreateLink(Action create) {
        try {
            create();
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    void AssertOutsideUntouched() {
        Assert.False(Directory.Exists(worker) || File.Exists(worker));
        Assert.True(File.Exists(outsideFile));
        Assert.True(File.GetAttributes(outsideFile).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void DeletesReadOnlyFiles() {
        TrellServer.DeleteWorkerDirectory(worker);
        Assert.False(Directory.Exists(worker));
        Assert.True(File.Exists(outsideFile));
    }

    [Fact]
    public void MissingDirectoryIsNotAnError() {
        TrellServer.DeleteWorkerDirectory(Path.Join(root, "missing"));
    }

    [Fact]
    public void DirectorySymlinkTargetIsUntouched() {
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(Path.Join(worker, "data", "linked"), outside))) {
            return;
        }
        TrellServer.DeleteWorkerDirectory(worker);
        AssertOutsideUntouched();
    }

    [Fact]
    public void FileSymlinkTargetIsUntouched() {
        if (!TryCreateLink(() => File.CreateSymbolicLink(Path.Join(worker, "src", "linked.txt"), outsideFile))) {
            return;
        }
        TrellServer.DeleteWorkerDirectory(worker);
        AssertOutsideUntouched();
    }

    [Fact]
    public void JunctionTargetIsUntouched() {
        if (!OperatingSystem.IsWindows()) {
            return;
        }
        var link = Path.Join(worker, "data", "junction");
        var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, outside]) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        mklink.WaitForExit();
        if (mklink.ExitCode != 0 || !Directory.Exists(link)) {
            return;
        }
        TrellServer.DeleteWorkerDirectory(worker);
        AssertOutsideUntouched();
    }

    [Fact]
    public void LinkedWorkerDirectoryRemovesOnlyTheLink() {
        var link = Path.Join(root, "linked-worker");
        if (!TryCreateLink(() => Directory.CreateSymbolicLink(link, outside))) {
            return;
        }
        TrellServer.DeleteWorkerDirectory(link);
        Assert.False(Directory.Exists(link) || File.Exists(link));
        Assert.True(File.Exists(outsideFile));
        Assert.True(File.GetAttributes(outsideFile).HasFlag(FileAttributes.ReadOnly));
    }
}
