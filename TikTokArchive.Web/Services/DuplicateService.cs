using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TikTokArchive.Entities;
using TikTokArchive.Web.Options;

namespace TikTokArchive.Web.Services;

public enum DuplicateMatchKind
{
    /// <summary>Every video in the group has the same SHA-256: byte-identical files.</summary>
    Exact,
    /// <summary>Linked by perceptual hash: the same footage, re-encoded (typically a repost).</summary>
    Visual
}

/// <summary>
/// One video in a duplicate group, compared with the group's original (its oldest post).
/// <c>Similarity</c> is the visual match to the original, 0–1; null for the original itself,
/// for identical files, or when either side has no visual fingerprint (it joined the group
/// through another member).
/// </summary>
public record DuplicateMember(Video Video, bool IsOriginal, bool IdenticalToOriginal, double? Similarity);

/// <summary>One set of videos the finder thinks are the same, oldest-posted first.</summary>
public record DuplicateGroup(DuplicateMatchKind Kind, List<DuplicateMember> Members)
{
    public string Key => string.Join("-", Members.Select(m => m.Video.Id).Order());
}

public record DuplicateScanStats(int TotalVideos, int Hashed, int Queued, int Errors, int WithoutVisualFingerprint);

public record DuplicateGroupPage(List<DuplicateGroup> Groups, int TotalGroups, int TotalVideosInGroups);

public interface IDuplicateService
{
    Task<DuplicateGroupPage> GetDuplicateGroupsAsync(int page = 1, int pageSize = 10, CancellationToken ct = default);
    Task<DuplicateScanStats> GetStatsAsync(CancellationToken ct = default);

    /// <summary>Queues every video for re-hashing (e.g. after changing ffmpeg or the media folder).</summary>
    Task<int> RescanAllAsync(CancellationToken ct = default);

    /// <summary>Queues only the videos that couldn't be hashed at all (missing or unreadable file).</summary>
    Task<int> RetryErrorsAsync(CancellationToken ct = default);

    /// <summary>Marks every pair in the group as "not duplicates" so it stops being grouped.</summary>
    Task DismissGroupAsync(IReadOnlyCollection<int> videoIds, CancellationToken ct = default);

    Task<int> GetDismissalCountAsync(CancellationToken ct = default);
    Task<int> ClearDismissalsAsync(CancellationToken ct = default);
}

public class DuplicateService : IDuplicateService
{
    private readonly IDbContextFactory<TikTokArchiveDbContext> dbContextFactory;
    private readonly DuplicateHashSignal hashSignal;
    private readonly DuplicateDetectionOptions options;

    public DuplicateService(
        IDbContextFactory<TikTokArchiveDbContext> dbContextFactory,
        DuplicateHashSignal hashSignal,
        IOptions<DuplicateDetectionOptions> options)
    {
        this.dbContextFactory = dbContextFactory;
        this.hashSignal = hashSignal;
        this.options = options.Value;
    }

    private sealed record Fingerprint(int Id, string? ContentHash, ulong[]? Frames, double? Duration);

    public async Task<DuplicateGroupPage> GetDuplicateGroupsAsync(int page = 1, int pageSize = 10, CancellationToken ct = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);

        // Only the hashes come into memory — a few dozen bytes per video, so even a large
        // archive is cheap to compare in full on each page load.
        var fingerprints = (await dbContext.Videos
                .AsNoTracking()
                .Where(v => v.ContentHash != null)
                .Select(v => new { v.Id, v.ContentHash, v.PerceptualHash, v.DurationSeconds })
                .ToListAsync(ct))
            .Select(v => new Fingerprint(v.Id, v.ContentHash, VideoFingerprinter.Decode(v.PerceptualHash), v.DurationSeconds))
            .ToList();

        var dismissed = (await dbContext.DuplicateDismissals
                .AsNoTracking()
                .Select(d => new { d.VideoIdA, d.VideoIdB })
                .ToListAsync(ct))
            .Select(d => (d.VideoIdA, d.VideoIdB))
            .ToHashSet();

        var clusters = FindClusters(fingerprints, dismissed);

        // Biggest groups first, then the most recently archived activity.
        var ordered = clusters
            .OrderByDescending(c => c.Members.Count)
            .ThenByDescending(c => c.Members.Max())
            .ToList();

        var pageClusters = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        var ids = pageClusters.SelectMany(c => c.Members).ToList();

        var videos = await dbContext.Videos
            .AsNoTracking()
            .Include(v => v.Creator)
            .Include(v => v.Tags).ThenInclude(vt => vt.Tag)
            .Where(v => ids.Contains(v.Id))
            .AsSplitQuery()
            .ToDictionaryAsync(v => v.Id, ct);

        var byId = fingerprints.ToDictionary(f => f.Id);
        var groups = pageClusters
            .Select(c =>
            {
                var ordered = c.Members
                    .Where(videos.ContainsKey)
                    .Select(id => videos[id])
                    .OrderBy(v => v.CreatedAt)
                    .ThenBy(v => v.Id)
                    .ToList();
                if (ordered.Count < 2) return null; // members deleted between the two queries

                var original = byId[ordered[0].Id];
                var members = ordered
                    .Select((v, i) =>
                    {
                        if (i == 0) return new DuplicateMember(v, true, false, null);
                        var f = byId[v.Id];
                        var identical = f.ContentHash == original.ContentHash;
                        double? similarity = !identical && f.Frames != null && original.Frames != null
                            ? VideoFingerprinter.Similarity(f.Frames, original.Frames)
                            : null;
                        return new DuplicateMember(v, false, identical, similarity);
                    })
                    .ToList();

                var exact = members.Skip(1).All(m => m.IdenticalToOriginal);
                return new DuplicateGroup(exact ? DuplicateMatchKind.Exact : DuplicateMatchKind.Visual, members);
            })
            .OfType<DuplicateGroup>()
            .ToList();

        return new DuplicateGroupPage(groups, ordered.Count, ordered.Sum(c => c.Members.Count));
    }

    private sealed class Cluster
    {
        public List<int> Members { get; } = new();
    }

    /// <summary>
    /// Links videos that share a SHA-256 or whose perceptual hashes are close, then returns the
    /// connected components (union-find) with 2+ members. Matching is transitive on purpose: if
    /// a repost of a repost is closer to each neighbour than to the original, they still end up
    /// in one group. Dismissed pairs are never linked directly.
    /// </summary>
    private List<Cluster> FindClusters(List<Fingerprint> fingerprints, HashSet<(int, int)> dismissed)
    {
        var index = new Dictionary<int, int>(fingerprints.Count);
        for (var i = 0; i < fingerprints.Count; i++) index[fingerprints[i].Id] = i;

        var parent = Enumerable.Range(0, fingerprints.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }

        void Link(Fingerprint a, Fingerprint b)
        {
            var pair = a.Id < b.Id ? (a.Id, b.Id) : (b.Id, a.Id);
            if (dismissed.Contains(pair)) return;

            parent[Find(index[a.Id])] = Find(index[b.Id]);
        }

        // Exact matches: same SHA-256.
        foreach (var sameHash in fingerprints.GroupBy(f => f.ContentHash).Where(g => g.Count() > 1))
        {
            var members = sameHash.ToList();
            for (var i = 0; i < members.Count; i++)
                for (var j = i + 1; j < members.Count; j++)
                    Link(members[i], members[j]);
        }

        // Visual matches: sort by duration and only compare videos whose lengths agree, so this
        // is a sliding window rather than every pair in the archive.
        var visual = fingerprints
            .Where(f => f.Frames != null && f.Duration > 0)
            .OrderBy(f => f.Duration)
            .ToList();
        for (var i = 0; i < visual.Count; i++)
        {
            var a = visual[i];
            for (var j = i + 1; j < visual.Count; j++)
            {
                var b = visual[j];
                var tolerance = Math.Max(options.DurationToleranceSeconds,
                    options.DurationToleranceFraction * b.Duration!.Value);
                if (b.Duration!.Value - a.Duration!.Value > tolerance) break;

                if (VideoFingerprinter.Similarity(a.Frames!, b.Frames!) >= options.MinVisualSimilarity)
                {
                    Link(a, b);
                }
            }
        }

        var clusters = new Dictionary<int, Cluster>();
        for (var i = 0; i < fingerprints.Count; i++)
        {
            var root = Find(i);
            if (!clusters.TryGetValue(root, out var cluster))
            {
                clusters[root] = cluster = new Cluster();
            }
            cluster.Members.Add(fingerprints[i].Id);
        }

        return clusters.Values.Where(c => c.Members.Count > 1).ToList();
    }

    public async Task<DuplicateScanStats> GetStatsAsync(CancellationToken ct = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);

        var stats = await dbContext.Videos
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Queued = g.Count(v => v.HashedAt == null),
                // Hashing failed outright (no SHA-256). A missing visual fingerprint alone is
                // counted separately — retrying won't change it.
                Errors = g.Count(v => v.HashedAt != null && v.ContentHash == null),
                NoVisual = g.Count(v => v.ContentHash != null && v.PerceptualHash == null)
            })
            .FirstOrDefaultAsync(ct);

        return stats == null
            ? new DuplicateScanStats(0, 0, 0, 0, 0)
            : new DuplicateScanStats(stats.Total, stats.Total - stats.Queued, stats.Queued, stats.Errors, stats.NoVisual);
    }

    public async Task<int> RescanAllAsync(CancellationToken ct = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);
        var count = await dbContext.Videos
            .Where(v => v.HashedAt != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.HashedAt, (DateTime?)null)
                .SetProperty(v => v.HashErrorMessage, (string?)null), ct);
        hashSignal.Notify();
        return count;
    }

    public async Task<int> RetryErrorsAsync(CancellationToken ct = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);
        var count = await dbContext.Videos
            .Where(v => v.HashedAt != null && v.ContentHash == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.HashedAt, (DateTime?)null)
                .SetProperty(v => v.HashErrorMessage, (string?)null), ct);
        hashSignal.Notify();
        return count;
    }

    public async Task DismissGroupAsync(IReadOnlyCollection<int> videoIds, CancellationToken ct = default)
    {
        var ids = videoIds.Distinct().Order().ToList();
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);

        var existing = (await dbContext.DuplicateDismissals
                .Where(d => ids.Contains(d.VideoIdA) && ids.Contains(d.VideoIdB))
                .Select(d => new { d.VideoIdA, d.VideoIdB })
                .ToListAsync(ct))
            .Select(d => (d.VideoIdA, d.VideoIdB))
            .ToHashSet();

        for (var i = 0; i < ids.Count; i++)
        {
            for (var j = i + 1; j < ids.Count; j++)
            {
                if (existing.Contains((ids[i], ids[j]))) continue;
                dbContext.DuplicateDismissals.Add(new DuplicateDismissal
                {
                    VideoIdA = ids[i],
                    VideoIdB = ids[j],
                    DismissedAt = DateTime.UtcNow
                });
            }
        }

        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<int> GetDismissalCountAsync(CancellationToken ct = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.DuplicateDismissals.CountAsync(ct);
    }

    public async Task<int> ClearDismissalsAsync(CancellationToken ct = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.DuplicateDismissals.ExecuteDeleteAsync(ct);
    }
}
