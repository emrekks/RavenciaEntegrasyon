using System.Security.AccessControl;
using System.Security.Principal;
using MarketplaceHub.Infrastructure.Files;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// B06: PrivateFileStorage.DeleteAsync returns only when the file is not in its tenant's folder any more. File.Exists cannot say so (it answers
// "not there" for a file in a folder the process may not look into), so the delete itself is asked.
public sealed class PrivateFileDeleteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("private-file-delete-").FullName;
    private readonly Guid _tenant = Guid.CreateVersion7();
    private PrivateFileStorage Storage => new(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Folder => Path.Combine(_root, _tenant.ToString("N"));
    private Task<bool> DeleteAsync(string name) => Storage.DeleteAsync(_tenant, $"{_tenant:N}/{name}", CancellationToken.None);

    private string Write(string name)
    {
        var path = Path.Combine(Directory.CreateDirectory(Folder).FullName, name);
        File.WriteAllText(path, "x");
        return path;
    }

    [UnprivilegedFact]
    public async Task AFileInAFolderTheProcessMayNotLookInto_IsNotCalledGone()
    {
        var path = Write("hidden.pdf");
        using (new UndeletableFolder(Folder, path, hidden: true))
        {
            Assert.False(File.Exists(path));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DeleteAsync("hidden.pdf"));
        }
        Assert.True(File.Exists(path));
        Assert.True(await DeleteAsync("hidden.pdf"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task AMissingFileIsGoneOnlyWhileItsTenantFolderIsThere_AnEmptyOrMissingStorageProvesNothing()
    {
        Write("other.pdf");
        Assert.False(await DeleteAsync("never.pdf"));
        // An empty volume mounted before the files were restored: readable, but not the storage the file was written to.
        Directory.Delete(Folder, recursive: true);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DeleteAsync("other.pdf"));
        Directory.Delete(_root);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => DeleteAsync("other.pdf"));
    }

    [Fact]
    public async Task APathOutsideTheTenantsFolderIsRefusedByItsOwnType_AndNothingIsDeleted()
    {
        var path = Write("mine.pdf");
        await Assert.ThrowsAsync<PrivateFileBoundaryException>(() => Storage.DeleteAsync(Guid.CreateVersion7(), $"{_tenant:N}/mine.pdf", CancellationToken.None));
        await Assert.ThrowsAsync<PrivateFileBoundaryException>(() => Storage.DeleteAsync(_tenant, "../outside.pdf", CancellationToken.None));
        Assert.True(File.Exists(path));
    }
}

// Takes from the current account the right to delete the file (hidden: also to see it) until disposed: an access rule on Windows, the
// folder's mode elsewhere. Root ignores modes, so there a test that needs it does not hold; the tests never run as root.
internal sealed class UndeletableFolder : IDisposable
{
    private readonly Action _restore;

    public UndeletableFolder(string folder, string file, bool hidden = false)
    {
        if (OperatingSystem.IsWindows())
        {
            var account = WindowsIdentity.GetCurrent().User!;
            var onFile = new FileSystemAccessRule(account, FileSystemRights.Delete | (hidden ? FileSystemRights.ReadAttributes : 0), AccessControlType.Deny);
            var onFolder = new FileSystemAccessRule(account, FileSystemRights.DeleteSubdirectoriesAndFiles | (hidden ? FileSystemRights.ListDirectory : 0), AccessControlType.Deny);
            var fileInfo = new FileInfo(file);
            var folderInfo = new DirectoryInfo(folder);
            var fileRules = fileInfo.GetAccessControl();
            fileRules.AddAccessRule(onFile);
            fileInfo.SetAccessControl(fileRules);
            var folderRules = folderInfo.GetAccessControl();
            folderRules.AddAccessRule(onFolder);
            folderInfo.SetAccessControl(folderRules);
            _restore = () =>
            {
                if (!OperatingSystem.IsWindows()) return;
                folderRules.RemoveAccessRule(onFolder);
                folderInfo.SetAccessControl(folderRules);
                fileRules.RemoveAccessRule(onFile);
                fileInfo.SetAccessControl(fileRules);
            };
            return;
        }
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, hidden ? UnixFileMode.None : UnixFileMode.UserRead | UnixFileMode.UserExecute);
        _restore = () => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, mode); };
    }

    public void Dispose() => _restore();
}

// Root ignores folder permissions on Linux and macOS, so UndeletableFolder denies it nothing and the test would prove nothing
// (a cloud session runs as root; Validate does not, and runs these tests).
public sealed class UnprivilegedFactAttribute : FactAttribute
{
    public const string RootReason = "Root ignores folder permissions; run as an ordinary user (Validate does).";

    public static bool IsRoot => !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;

    public UnprivilegedFactAttribute()
    {
        if (IsRoot) Skip = RootReason;
    }
}
