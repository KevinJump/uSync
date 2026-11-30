using Umbraco.Cms.Core.Composing;

namespace uSync.Core.Mapping;

/// <summary>
///  The segment mappers registered on the site (empty unless a package adds one).
/// </summary>
public class SyncSegmentMapperCollection
    : BuilderCollectionBase<ISyncSegmentMapper>
{
    public SyncSegmentMapperCollection(Func<IEnumerable<ISyncSegmentMapper>> items)
        : base(items)
    { }

    /// <summary>
    ///  A collection with no mappers, segments pass through unchanged.
    /// </summary>
    public static SyncSegmentMapperCollection Empty { get; } = new(() => []);

    /// <summary>
    ///  The alias to write to the file for this site's segment.
    /// </summary>
    /// <remarks>
    ///  Blank segments, and segments no mapper handles, are returned unchanged.
    /// </remarks>
    public async Task<string?> GetExportSegmentAsync(string? segment)
    {
        var mapper = GetMapper(segment);
        if (mapper is null) return segment;
        return Fallback(await mapper.GetExportSegmentAsync(segment!), segment);
    }

    /// <summary>
    ///  This site's alias for a segment read from a file.
    /// </summary>
    /// <remarks>
    ///  Blank segments, and segments no mapper handles, are returned unchanged.
    /// </remarks>
    public async Task<string?> GetImportSegmentAsync(string? segment)
    {
        var mapper = GetMapper(segment);
        if (mapper is null) return segment;
        return Fallback(await mapper.GetImportSegmentAsync(segment!), segment);
    }

    private ISyncSegmentMapper? GetMapper(string? segment)
        => string.IsNullOrWhiteSpace(segment) || Count == 0
            ? null
            : this.FirstOrDefault(x => x.IsMapper(segment));

    // a mapper that returns nothing would turn a segment value into the default value.
    private static string? Fallback(string? mapped, string? segment)
        => string.IsNullOrWhiteSpace(mapped) ? segment : mapped;
}

public class SyncSegmentMapperCollectionBuilder
    : WeightedCollectionBuilderBase<SyncSegmentMapperCollectionBuilder,
        SyncSegmentMapperCollection, ISyncSegmentMapper>
{
    protected override SyncSegmentMapperCollectionBuilder This => this;
}
