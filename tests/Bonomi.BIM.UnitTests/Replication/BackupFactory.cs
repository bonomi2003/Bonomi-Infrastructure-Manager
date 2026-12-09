using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.UnitTests.Replication;

internal static class BackupFactory
{
    public static readonly Guid Fork = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly DateTimeOffset T0 = new(2026, 12, 9, 14, 0, 0, TimeSpan.Zero);

    public static BackupFileMetadata Full(decimal firstLsn, decimal lastLsn, Guid? fork = null)
        => new(Guid.NewGuid(), BackupType.Full, $"full_{lastLsn}.bak", firstLsn, lastLsn, fork ?? Fork,
            T0, ChecksumVerified: true);

    public static BackupFileMetadata Log(decimal firstLsn, decimal lastLsn, int secondsAfterT0 = 0, Guid? fork = null, bool checksumOk = true)
        => new(Guid.NewGuid(), BackupType.TransactionLog, $"log_{firstLsn}_{lastLsn}.trn", firstLsn, lastLsn,
            fork ?? Fork, T0.AddSeconds(secondsAfterT0), ChecksumVerified: checksumOk);
}
