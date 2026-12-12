using MatBill.Configuration;
using MatBill.Data.Entities;
using MatBill.Localization;
using MatBill.Storage;
using MatPlatform;

namespace MatBill.Services.Backup;

/// <summary>A place backups are written to: a folder, or a folder on a share of a NAS. A store knows names, nothing else.</summary>
public interface IBackupStore
{
    Task<IReadOnlyList<BackupFileInfo>> ListAsync(CancellationToken ct = default);

    Task WriteAsync(string name, Stream content, CancellationToken ct = default);

    Task<Stream> OpenReadAsync(string name, CancellationToken ct = default);

    Task DeleteAsync(string name, CancellationToken ct = default);

    /// <summary>Tries the target: is it there, can a file be written? The message says what is wrong in words.</summary>
    Task<(bool Ok, string Message)> CheckAsync(CancellationToken ct = default);
}

public sealed class LocalBackupStore(string folder) : IBackupStore
{
    public Task<IReadOnlyList<BackupFileInfo>> ListAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(folder))
        {
            return Task.FromResult<IReadOnlyList<BackupFileInfo>>([]);
        }

        IReadOnlyList<BackupFileInfo> list = [.. new DirectoryInfo(folder).EnumerateFiles().Where(f => BackupNames.IsBackup(f.Name))
            .Select(f => new BackupFileInfo(f.Name, f.LastWriteTimeUtc, f.Length))];
        return Task.FromResult(list);
    }

    public async Task WriteAsync(string name, Stream content, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        var path = PathOf(name);
        var partial = path + ".partial";
        await using (var file = File.Create(partial))
        {
            await content.CopyToAsync(file, ct);
        }

        File.Move(partial, path, overwrite: true);
    }

    public Task<Stream> OpenReadAsync(string name, CancellationToken ct = default) => Task.FromResult<Stream>(File.OpenRead(PathOf(name)));

    public Task DeleteAsync(string name, CancellationToken ct = default)
    {
        File.Delete(PathOf(name));
        return Task.CompletedTask;
    }

    public async Task<(bool Ok, string Message)> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".mb-probe-" + Guid.NewGuid().ToString("N")[..8]);
            await File.WriteAllTextAsync(probe, "probe", ct);
            File.Delete(probe);
            var free = new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace;
            return (true, Text.T("Backup.Store.FolderOk", folder, Fmt.FileSize(free)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (false, Text.T("Backup.Store.FolderFailed", folder, ex.Message));
        }
    }

    private string PathOf(string name)
    {
        if (!BackupNames.IsBackup(name) || name != Path.GetFileName(name))
        {
            throw new InvalidOperationException(Text.T("Backup.Service.NotABackupName"));
        }

        return Path.Combine(folder, name);
    }
}

public sealed class SmbBackupStore(SmbShare share) : IBackupStore
{
    public async Task<IReadOnlyList<BackupFileInfo>> ListAsync(CancellationToken ct = default)
        => [.. (await share.ListAsync(string.Empty, ct)).Where(f => BackupNames.IsBackup(f.Name)).Select(f => new BackupFileInfo(f.Name, f.ModifiedUtc, f.Size))];

    public Task WriteAsync(string name, Stream content, CancellationToken ct = default) => share.WriteAsync(Checked(name), content, ct);

    public Task<Stream> OpenReadAsync(string name, CancellationToken ct = default) => share.OpenReadAsync(Checked(name), ct);

    public Task DeleteAsync(string name, CancellationToken ct = default) => share.DeleteAsync(Checked(name), ct);

    public async Task<(bool Ok, string Message)> CheckAsync(CancellationToken ct = default)
    {
        var check = await share.CheckAsync(ct);
        return (check.Ok, check.Ok && check.FreeBytes is { } free ? Text.T("Backup.Store.Free", check.Message, Fmt.FileSize(free)) : check.Message);
    }

    private static string Checked(string name)
        => BackupNames.IsBackup(name) && name == Path.GetFileName(name) ? name : throw new InvalidOperationException(Text.T("Backup.Service.NotABackupName"));
}

/// <summary>
/// MatCloud (contract 1.29.0 "Backups", through MatPlatform's <see cref="MatCloudConnection"/>): the backups of MatBill in the connected account, of every MatBill
/// connected to it (a new server restores the old one's). Names are the files' names; MatCloud keeps the last 10 of this instance, and only the backups of this
/// instance are ever deleted here. A refusal of MatCloud becomes a <see cref="StorageException"/> with its message, like a NAS that refuses.
/// </summary>
public sealed class MatCloudBackupStore(MatCloudConnection cloud) : IBackupStore
{
    public async Task<IReadOnlyList<BackupFileInfo>> ListAsync(CancellationToken ct = default)
        => [.. (await Items(ct)).Where(b => BackupNames.IsBackup(b.Name)).Select(b => new BackupFileInfo(b.Name, b.CreatedAt.UtcDateTime, b.Size))];

    public Task WriteAsync(string name, Stream content, CancellationToken ct = default)
        => Call(() => cloud.UploadBackupAsync(Checked(name), content, keep: 10, encrypted: BackupNames.IsEncrypted(name), ct));

    public async Task<Stream> OpenReadAsync(string name, CancellationToken ct = default)
    {
        var item = (await Items(ct)).Where(b => b.Name == Checked(name)).OrderByDescending(b => b.OwnDevice).ThenByDescending(b => b.CreatedAt).FirstOrDefault()
            ?? throw new StorageException(Text.T("Backup.Store.CloudMissing", name));
        var temp = new FileStream(Path.Combine(Path.GetTempPath(), "mb-cloud-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            await Call(() => cloud.DownloadBackupAsync(item.Id, temp, ct));
            temp.Position = 0;
            return temp;
        }
        catch
        {
            await temp.DisposeAsync();
            throw;
        }
    }

    public async Task DeleteAsync(string name, CancellationToken ct = default)
    {
        foreach (var item in (await Items(ct)).Where(b => b.Name == Checked(name) && b.OwnDevice))
        {
            await Call(() => cloud.DeleteBackupAsync(item.Id, ct));
        }
    }

    public async Task<(bool Ok, string Message)> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            var list = await cloud.ListBackupsAsync(ct);
            var status = await cloud.GetStatusAsync(ct);
            return (true, Text.T("Backup.Store.CloudOk", status.Server?.TrimEnd('/') ?? "", status.UserName ?? "",
                list.QuotaBytes is { } quota ? Fmt.FileSize(Math.Max(0, quota - list.UsedBytes)) : "–"));
        }
        catch (MatCloudException ex)
        {
            return (false, ex.Message);
        }
    }

    private async Task<IReadOnlyList<MatCloudBackup>> Items(CancellationToken ct)
    {
        MatCloudBackupList? list = null;
        await Call(async () => list = await cloud.ListBackupsAsync(ct));
        return list!.Items;
    }

    private static async Task Call(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (MatCloudException ex)
        {
            throw new StorageException(ex.Message, ex);
        }
    }

    private static string Checked(string name)
        => BackupNames.IsBackup(name) && name == Path.GetFileName(name) ? name : throw new InvalidOperationException(Text.T("Backup.Service.NotABackupName"));
}

/// <summary>File names of backups: <c>matbill-{plan}-{yyyyMMdd-HHmmss}.mbbackup</c>, with <c>.enc</c> added when the file is encrypted.</summary>
public static class BackupNames
{
    public const string Extension = ".mbbackup";

    public const string EncryptedExtension = ".mbbackup.enc";

    public static bool IsBackup(string name) => name.StartsWith("matbill-", StringComparison.Ordinal) && (name.EndsWith(Extension, StringComparison.Ordinal) || name.EndsWith(EncryptedExtension, StringComparison.Ordinal));

    public static bool IsEncrypted(string name) => name.EndsWith(EncryptedExtension, StringComparison.Ordinal);

    public static string Make(string label, DateTime utc, bool encrypted)
    {
        var slug = new string([.. label.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        slug = slug.Length == 0 ? "backup" : slug.Length > 40 ? slug[..40].TrimEnd('-') : slug;
        return $"matbill-{slug}-{utc:yyyyMMdd-HHmmss}" + (encrypted ? EncryptedExtension : Extension);
    }

    /// <summary>The plan label of a file name made by <see cref="Make"/>, for the files of one plan; null when the name does not follow the pattern.</summary>
    public static string? LabelOf(string name)
    {
        if (!IsBackup(name))
        {
            return null;
        }

        var core = name["matbill-".Length..];
        core = core.EndsWith(EncryptedExtension, StringComparison.Ordinal) ? core[..^EncryptedExtension.Length] : core[..^Extension.Length];
        var cut = core.Length - "yyyyMMdd-HHmmss".Length - 1;
        return cut > 0 ? core[..cut] : null;
    }
}

/// <summary>Makes the store of a target (the settings of a <see cref="BackupTarget"/>).</summary>
public sealed class BackupStoreFactory(ConfigStore config, SecretProtector secrets, MatCloudConnection cloud)
{
    public IBackupStore Create(BackupTarget target) => target.Kind switch
    {
        BackupTargetKind.Local => new LocalBackupStore(LocalFolder(target.Path)),
        BackupTargetKind.MatCloud => new MatCloudBackupStore(cloud),
        _ => new SmbBackupStore(new SmbShare(new SmbOptions(target.Host ?? "", target.Share ?? "", target.Path, target.Domain, target.UserName, secrets.Unprotect(target.PasswordProtected)))),
    };

    /// <summary>A relative folder is inside the data volume, so that "backups" ends up in the volume and not somewhere in the container.</summary>
    private string LocalFolder(string path) => Path.IsPathRooted(path) ? path : Path.Combine(config.DataDir, string.IsNullOrWhiteSpace(path) ? "backups" : path);
}
