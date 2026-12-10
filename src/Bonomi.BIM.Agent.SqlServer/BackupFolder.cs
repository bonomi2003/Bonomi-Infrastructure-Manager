namespace Bonomi.BIM.Agent.SqlServer;

/// <summary>O SQL Server negou a criação da pasta do backup (xp_create_subdir exige sysadmin).</summary>
public sealed class BackupFolderDeniedException(string message) : Exception(message);

/// <summary>
/// Pasta do banco dentro de BackupDirectory (SDD §30, D57). Primeiro pelo SQL Server (no Linux cria como mssql); se ele
/// negar por permissão, o próprio agente cria, com a permissão da pasta-mãe, e o login do agente não precisa de sysadmin.
/// </summary>
public static class BackupFolder
{
    public static async Task EnsureAsync(Func<CancellationToken, Task> viaSql, string localDirectory, CancellationToken ct)
    {
        try { await viaSql(ct); }
        catch (BackupFolderDeniedException) { CreateLocal(localDirectory); }
    }

    public static bool IsPermissionDenied(int number, string message)
        => number == 229
           || message.Contains("member of 'sysadmin'", StringComparison.OrdinalIgnoreCase)
           || (message.Contains("xp_create_subdir", StringComparison.OrdinalIgnoreCase)
               && message.Contains("permission", StringComparison.OrdinalIgnoreCase));

    private static void CreateLocal(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(full);
        if (OperatingSystem.IsWindows()) return; // no Windows a pasta herda a ACL da pasta-mãe
        var parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar));
        if (parent is not null) File.SetUnixFileMode(full, File.GetUnixFileMode(parent));
    }
}
