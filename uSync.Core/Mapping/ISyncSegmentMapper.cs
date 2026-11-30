namespace uSync.Core.Mapping;

/// <summary>
///  Translates content segment aliases when content is serialized and deserialized.
/// </summary>
/// <remarks>
/// <para>
///  Some segments are named after values that differ between sites (for example a
///  database id). A segment mapper turns those aliases into a portable form for the
///  uSync file, and turns the portable form back into this site's alias on import.
/// </para>
/// <para>
///  Register a mapper in a composer:
///  <c>builder.WithCollectionBuilder&lt;SyncSegmentMapperCollectionBuilder&gt;().Add&lt;MyMapper&gt;();</c>
/// </para>
/// </remarks>
public interface ISyncSegmentMapper
{
    /// <summary>
    ///  Does this mapper handle the segment? Called with both the site alias (on export)
    ///  and the portable alias (on import).
    /// </summary>
    bool IsMapper(string segment);

    /// <summary>
    ///  Turn this site's segment alias into the portable alias written to the file.
    /// </summary>
    Task<string> GetExportSegmentAsync(string segment);

    /// <summary>
    ///  Turn the portable segment alias from a file into this site's alias.
    /// </summary>
    /// <remarks>
    ///  Return the segment unchanged when it can't be resolved.
    /// </remarks>
    Task<string> GetImportSegmentAsync(string segment);
}
