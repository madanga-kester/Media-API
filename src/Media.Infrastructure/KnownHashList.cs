using Microsoft.EntityFrameworkCore;
using Media.Application;
using Media.Domain;

namespace Media.Infrastructure;

public sealed class DatabaseKnownHashList(MediaDb db) : IKnownHashList
{
    public Task<BlockedHash?> FindAsync(string sha256, CancellationToken ct) =>
        db.BlockedHashes.AsNoTracking().SingleOrDefaultAsync(x => x.Sha256 == sha256, ct);
}
