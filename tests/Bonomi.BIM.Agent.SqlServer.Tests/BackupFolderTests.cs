using Bonomi.BIM.Agent.SqlServer;

namespace Bonomi.BIM.Agent.SqlServer.Tests;

[Trait("Req", "D57")]
public sealed class BackupFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bim-pasta-{Guid.NewGuid():N}");

    public BackupFolderTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Uses_sql_when_it_works()
    {
        var calls = 0;
        await BackupFolder.EnsureAsync(_ => { calls++; return Task.CompletedTask; }, Path.Combine(_root, "Fiado"), default);
        Assert.Equal(1, calls);
        Assert.False(Directory.Exists(Path.Combine(_root, "Fiado")));
    }

    [Theory]
    [InlineData("The EXECUTE permission was denied on the object 'xp_create_subdir', database 'mssqlsystemresource', schema 'sys'.")]
    [InlineData("Error executing 'xp_create_subdir': Permission denied. User must be a member of 'sysadmin' server role.")]
    public async Task Permission_denied_falls_back_to_local_folder(string message)
    {
        var local = Path.Combine(_root, "FiadoDigital");
        await BackupFolder.EnsureAsync(_ => throw new BackupFolderDeniedException(message), local, default);
        Assert.True(Directory.Exists(local));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(File.GetUnixFileMode(_root), File.GetUnixFileMode(local)); // o SQL Server (mssql) precisa gravar
    }

    [Fact]
    public async Task Other_errors_are_not_hidden()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BackupFolder.EnsureAsync(_ => throw new InvalidOperationException("disco cheio"), Path.Combine(_root, "X"), default));
    }

    [Theory]
    [InlineData(229, "qualquer", true)]
    [InlineData(0, "User must be a member of 'sysadmin' server role.", true)]
    [InlineData(3201, "Cannot open backup device", false)]
    public void Recognizes_permission_errors(int number, string message, bool denied)
        => Assert.Equal(denied, BackupFolder.IsPermissionDenied(number, message));
}
