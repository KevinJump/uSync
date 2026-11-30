using Jumoo.Json;

using Microsoft.Extensions.Logging;

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Entities;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Extensions;

using uSync.Core.Cache;
using uSync.Core.Mapping;
using uSync.Core.Models;
using uSync.Core.Serialization.Models;
using uSync.Core.Serialization.Extensions;

using static uSync.Core.Extensions.ObjectPropertyExtensions;

namespace uSync.Core.Serialization.Serializers;

public abstract class ContentSerializerBase<TObject> : SyncTreeSerializerBase<TObject>, ISyncContentSerializer<TObject>, ISyncCachedSerializer
    where TObject : IContentBase
{
    /// <summary>
    ///  keys of the items created during the current import (null when no import cache is active).
    /// </summary>
    /// <remarks>
    ///  a parent created by this import can only have children this import created, and they
    ///  are found by key - so we don't need to look through its children by name when creating
    ///  new items beneath it (which on a first import means loading every sibling for every item).
    /// </remarks>
    private ConcurrentDictionary<Guid, byte>? _createdKeys;

    /// <inheritdoc/>
    public virtual void InitializeCache() => _createdKeys = new();

    /// <inheritdoc/>
    public virtual void DisposeCache() => _createdKeys = null;

    /// <summary>
    ///  was the item with this key created by the current import?
    /// </summary>
    protected bool WasCreatedThisImport(Guid key)
        => _createdKeys?.ContainsKey(key) is true;

    protected UmbracoObjectTypes umbracoObjectType;
    protected UmbracoObjectTypes containerType = UmbracoObjectTypes.Unknown;

    protected SyncValueMapperCollection syncMappers;

    /// <summary>
    ///  translates segment aliases between this site and the uSync file.
    /// </summary>
    protected SyncSegmentMapperCollection segmentMappers;

    protected readonly IShortStringHelper shortStringHelper;

    protected ILanguageService _languageService;
    protected IRelationService relationService;

    protected string relationAlias = string.Empty;

    [Obsolete("Use the constructor with SyncSegmentMapperCollection, will be removed in v19")]
    public ContentSerializerBase(
        IEntityService entityService,
        ILanguageService languageService,
        IRelationService relationService,
        IShortStringHelper shortStringHelper,
        ILogger<ContentSerializerBase<TObject>> logger,
        UmbracoObjectTypes umbracoObjectType,
        SyncValueMapperCollection syncMappers)
        : this(entityService, languageService, relationService, shortStringHelper, logger, umbracoObjectType, syncMappers, SyncSegmentMapperCollection.Empty)
    { }

    public ContentSerializerBase(
        IEntityService entityService,
        ILanguageService languageService,
        IRelationService relationService,
        IShortStringHelper shortStringHelper,
        ILogger<ContentSerializerBase<TObject>> logger,
        UmbracoObjectTypes umbracoObjectType,
        SyncValueMapperCollection syncMappers,
        SyncSegmentMapperCollection segmentMappers)
        : base(entityService, logger)
    {
        this.shortStringHelper = shortStringHelper;

        this.umbracoObjectType = umbracoObjectType;
        this.syncMappers = syncMappers;
        this.segmentMappers = segmentMappers;

        _languageService = languageService;
        this.relationService = relationService;
    }

    /// <summary>
    ///  Initialize the XElement with the core Key, Name, Level values
    /// </summary>
    protected virtual XElement InitializeNode(TObject item, string typeName, SyncSerializerOptions options)
    {
        var node = InitializeBaseNode(item, ItemAlias(item), GetLevel(item));

        // are we only serializing some cultures ? 
        var cultures = options.GetSetting(uSyncConstants.CultureKey, string.Empty);
        if (ContentSerializerBase<TObject>.IsPartialCultureElement(item, cultures))
        {
            node.Add(new XAttribute(uSyncConstants.CultureKey, cultures));
        }

        // are we only serializing some segments ? 
        var segments = options.GetSetting(uSyncConstants.SegmentKey, string.Empty);
        if (ContentSerializerBase<TObject>.IsPartialSegmentElement(item, segments))
        {
            node.Add(new XAttribute(uSyncConstants.SegmentKey, segments));
        }

        // are we including the default (not variant) values in the serialized result? 
        // we only worry about this when we are passing partial cultures or segments 
        // to the file, when we sync complete content items, this is redundant. 
        if (IncludeDefaultValues(options) && ContentSerializerBase<TObject>.IsPartialElement(item, cultures, segments))
        {
            node.Add(new XAttribute(uSyncConstants.DefaultsKey, true));
        }

        return node;
    }

    /// <summary>
    ///  are the default (not variant) values written for partial culture/segment exports?
    /// </summary>
    private static bool IncludeDefaultValues(SyncSerializerOptions options)
        => options.GetSetting(uSyncConstants.DefaultsKey, false);

    private static bool IsPartialCultureElement(TObject item, string cultures)
        => IsLimitedList(cultures) && item.ContentType.VariesByCulture();

    private static bool IsPartialSegmentElement(TObject item, string segments)
        => IsLimitedList(segments) && item.ContentType.VariesBySegment();

    /// <summary>
    ///  does the setting limit what we serialize? (blank or a wildcard means everything)
    /// </summary>
    private static bool IsLimitedList(string values)
    {
        var list = values.ToDelimitedList();
        return list.Count > 0 && !list.InvariantContains("*");
    }

    private static bool IsPartialElement(TObject item, string cultures, string segments)
        => IsPartialCultureElement(item, cultures) || IsPartialSegmentElement(item, segments);

    /// <summary>
    ///  Calculate the level for this item
    /// </summary>
    /// <remarks>
    ///  Trashed items get a level + 100, so they get processed last
    /// </remarks>
    protected virtual int GetLevel(TObject item)
        => item.Trashed ? 100 + item.Level : item.Level;

    private IEntitySlim? GetTrashedParent(TObject item)
    {
        if (!item.Trashed || string.IsNullOrWhiteSpace(relationAlias)) return null;

        var parents = relationService.GetByChild(item, relationAlias);
        if (parents != null && parents.Any())
        {
            return syncMappers.EntityCache.GetEntity(parents.FirstOrDefault()?.ParentId ?? 0);
        }

        return null;
    }

    protected virtual async Task<XElement> SerializeInfoAsync(TObject item, SyncSerializerOptions options)
    {
        var info = new XElement(uSyncConstants.Xml.Info);

        // find parent. 
        var parentKey = Guid.Empty;
        var parentName = "";
        if (item.ParentId != -1)
        {
            var cachedItem = GetCachedName(item.ParentId);
            if (cachedItem != null)
            {
                parentKey = cachedItem.Key;
                parentName = cachedItem.Name;
            }
            else
            {
                var parent = await FindParentByIdAsync(item.ParentId);
                if (parent != null)
                {
                    parentKey = parent.Key;
                    parentName = parent.Name;
                }
                else
                {
                    // the parent might not be of our object type (e.g a blueprint's
                    // parent can be a DocumentBlueprintContainer, not a DocumentBlueprint)
                    // so fall back to an untyped lookup rather than losing the parent entirely.
                    var entity = syncMappers.EntityCache.GetEntity(item.ParentId);
                    if (entity != null)
                    {
                        parentKey = entity.Key;
                        parentName = entity.Name ?? parentName;
                    }
                }
            }
        }

        info.Add(new XElement(uSyncConstants.Xml.Parent, new XAttribute(uSyncConstants.Xml.Key, parentKey), parentName));
        info.Add(new XElement(uSyncConstants.Xml.Path, GetItemPath(item)));
        info.Add(GetTrashedInfo(item));
        info.Add(new XElement("ContentType", item.ContentType.Alias));
        info.Add(new XElement("CreateDate", item.CreateDate.ToString("s")));

        var cultures = options.GetCultures();

        // culture codes are written in standard casing (en-US). a language stored as 'en-us'
        // would otherwise export differently depending on the Umbraco version (18.2+
        // normalise culture names when loading content, but not property values).
        var title = new XElement(uSyncConstants.Xml.NodeName, new XAttribute("Default", item.Name ?? item.Id.ToString()));
        foreach (var culture in item.AvailableCultures.OrderBy(x => x))
        {
            if (cultures.IsValidOrBlank(culture))
            {
                title.Add(new XElement(uSyncConstants.Xml.Name, item.GetCultureName(culture),
                    new XAttribute("Culture", culture.EnsureCultureCode()!)));
            }
        }
        info.Add(title);

        if (!options.GetSetting<bool>(uSyncConstants.DefaultSettings.IgnoreSortOrder, uSyncConstants.DefaultSettings.IgnoreSortOrder_Default))
        {
            info.Add(new XElement(uSyncConstants.Xml.SortOrder, item.SortOrder));
        }

        return info;
    }

    /// <summary>
    ///  get the trash information (including non-trashed parent)
    /// </summary>
    private XElement GetTrashedInfo(TObject item)
    {
        var trashed = new XElement(uSyncConstants.Xml.Trashed, item.Trashed);
        if (item.Trashed)
        {
            var trashedParent = GetTrashedParent(item);
            if (trashedParent != null)
            {
                trashed.Add(new XAttribute(uSyncConstants.Xml.Parent, trashedParent.Key));
            }
        }
        return trashed;
    }

    /// <summary>
    ///  Things not to serialize (mediaSerializer overrides this, for Auto properties)
    /// </summary>
    protected string[] dontSerialize = [];

    /// <summary>
    ///  serialize all the properties for the item
    /// </summary>
    protected virtual async Task<XElement> SerializePropertiesAsync(TObject item, SyncSerializerOptions options)
    {
        var cultures = options.GetCultures();
        var segments = options.GetSegments();
        var isPartial = ContentSerializerBase<TObject>.IsPartialElement(item,
            options.GetSetting(uSyncConstants.CultureKey, string.Empty),
            options.GetSetting(uSyncConstants.SegmentKey, string.Empty));
        var includeDefaults = !isPartial || IncludeDefaultValues(options);

        var excludedProperties = GetExcludedProperties(options);
        var excludedPropertiesPattern = GetExcludedPropertiesPattern(options);
        var availableCultures = item.AvailableCultures.ToList();

        var node = new XElement("Properties");
        var includedProperties = item.Properties
            .Where(x => !excludedProperties.InvariantContains(x.Alias));

        if (excludedPropertiesPattern is not null)
        {
            includedProperties = includedProperties
             .Where(x => !excludedPropertiesPattern.IsMatch(x.Alias));
        }

        foreach (var property in includedProperties.OrderBy(x => x.Alias))
        {
            if (property?.Values is null) continue;

            var elements = new List<XElement>();

            // this can cause us false change readings
            // but we need to preserve the values if they are blank
            // because we have to be able to set them to blank when we deserialize them.
            foreach (var value in property.Values.OrderBy(x => x.Culture ?? "").ThenBy(x => x.Segment ?? ""))
            {
                var valueNode = new XElement("Value");

                var hasCulture = !string.IsNullOrWhiteSpace(value.Culture);
                var hasSegment = !string.IsNullOrWhiteSpace(value.Segment);

                // a) no culture or segment, valid if we are including default values
                // b) otherwise both the culture and the segment (when set) must be valid,
                //    segments are overrides of a culture value, so they go with their culture.
                var validNode = !hasCulture && !hasSegment
                    ? includeDefaults
                    : cultures.IsValidOrBlank(value.Culture!) && segments.IsValidOrBlank(value.Segment!);

                // always label the value, even when it isn't valid for this export,
                // so it can't be read back as the invariant/default value (#1184).
                if (hasCulture)
                    valueNode.Add(new XAttribute("Culture", value.Culture.EnsureCultureCode() ?? string.Empty));

                if (hasSegment)
                {
                    // the segments setting holds this site's aliases, so validNode (above)
                    // checks the alias before it is mapped for the file.
                    valueNode.Add(new XAttribute("Segment", await segmentMappers.GetExportSegmentAsync(value.Segment) ?? string.Empty));
                }

                if (validNode)
                {
                    valueNode.Add(new XCData(await GetExportValueAsync(GetPropertyValue(item, value, options), property.PropertyType, value.Culture!, value.Segment!)));
                    elements.Add(valueNode);
                }
            }


            if (property.PropertyType.VariesByCulture())
            {
                foreach (var culture in availableCultures)
                {
                    if (!cultures.IsValid(culture)) continue;

                    // add a blank value for any missing culture values.
                    if (!property.Values.Any(x => (x.Culture ?? "").Equals(culture, StringComparison.OrdinalIgnoreCase)))
                    {
                        elements.Add(new XElement("Value",
                            new XAttribute("Culture", culture.EnsureCultureCode()!),
                            new XCData(string.Empty)));
                    }
                }
            }
            else if (includeDefaults && (property.Values == null || property.Values.Count == 0))
            {
                // add a blank one, for change clarity
                // we do it like this because then it doesn't get collapsed in the XML serialization
                elements.Add(new XElement("Value",
                    new XCData(string.Empty)));

            }

            if (elements.Count > 0)
            {
                // we sort them at the end because we might end up adding a blank culture value last.
                // segments are sorted by the alias written to the file (after mapping), otherwise
                // they come out in whatever order the item holds them, which differs between an
                // unsaved item and the database, and between sites.
                var propertyNode = new XElement(property.Alias);
                propertyNode.Add(elements
                    .OrderBy(x => x.Attribute("Culture").ValueOrDefault(""))
                    .ThenBy(x => x.Attribute("Segment").ValueOrDefault(""), StringComparer.Ordinal));
                node.Add(propertyNode);
            }
        }

        return node;
    }

    // allows us to switch between published / edited easier.
    protected virtual object? GetPropertyValue(TObject content, IPropertyValue value, SyncSerializerOptions options)
        => value.EditedValue;

    protected override async Task<SyncAttempt<TObject>> CanDeserializeAsync(XElement node, SyncSerializerOptions options)
    {
        if (options.FailOnMissingParent)
        {
            // check the parent exists. 
            if (!(await this.HasParentItemAsync(node)))
            {
                return SyncAttempt<TObject>.Fail(node.GetAlias(), ChangeType.ParentMissing, $"The parent node for this item is missing, and configuration is set to not import when a parent is missing");

            }
        }
        return SyncAttempt<TObject>.Succeed("No check", ChangeType.NoChange);
    }

    protected abstract int RecycleBinId { get; }

    /// <summary>
    ///  last chance creation of a missing parent - used by blueprints to create
    ///  the DocumentBlueprintContainer folder chain the blueprint lives in.
    /// </summary>
    /// <remarks>
    ///  returns null by default, serializers that can create their own parents
    ///  (e.g the blueprint serializer) override this.
    /// </remarks>
    protected virtual Task<SyncParentItem?> CreateParentIfMissingAsync(XElement parentNode, string path)
        => Task.FromResult<SyncParentItem?>(null);

    /// <summary>
    ///  calculate what the parent, path and level should be for this item, based on the info in the file, and the current state of the system.
    /// </summary>
    protected async Task<(int parentId, string nodePath, int nodeLevel)> GetParentPathAndLevelAsync(TObject item, XElement node)
    {
        var isTrashed = node.IsTrashed();
        if (isTrashed && item.ParentId == Constants.System.Root)
            return (RecycleBinId, string.Empty, 1);

        var parentId = -1;
        var nodeLevel = item.CalculateNodeLevel(default);
        var nodePath = item.CalculateNodePath(default);

        var parentNode = node.GetParentNode();
        if (parentNode is null)
            return (parentId, nodePath, nodeLevel);

        var parentItem = await FindParentAsync(parentNode, false);
        if (parentItem is not null)
            return (parentItem.Id, item.CalculateNodePath(parentItem), item.CalculateNodeLevel(parentItem));

        // look for the parent by path. 
        var friendlyPath = node.GetPath();
        if (string.IsNullOrWhiteSpace(friendlyPath))
            return (parentId, nodePath, nodeLevel);

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Find Parent failed, will search by path {FriendlyPath}", friendlyPath);

        parentItem = await FindParentByPathAsync(friendlyPath);

        // last chance - let the serializer create the parent if it can
        // (blueprints create the missing DocumentBlueprintContainer folders).
        parentItem ??= await CreateParentIfMissingAsync(parentNode, friendlyPath);

        return (parentItem?.Id ?? parentId, nodePath, nodeLevel);
    }

    protected virtual async Task<IEnumerable<uSyncChange>> DeserializeBaseAsync(TObject item, XElement node, SyncSerializerOptions options)
    {
        var info = node?.Element(uSyncConstants.Xml.Info);
        if (node is null || info is null) return [];

        var changes = new List<uSyncChange>();

        var (parentId, nodePath, nodeLevel) = await GetParentPathAndLevelAsync(item, info);

        // On an existing item that we are going to save, we don't set Path or Level ourselves:
        // with Path, Level and UpdateDate all dirty, Umbraco treats the save as a descendant
        // of a bulk move and skips saving property values (#1300). Instead we move the item
        // with the service (which also updates the descendants), or set the ParentId and let
        // the repository work out the path and level when the item is saved.
        var setPathAndLevel = item.HasIdentity is false || options.DoNotSave;

        if (item.ParentId != parentId)
        {
            changes.AddUpdate(uSyncConstants.Xml.Parent, item.ParentId, parentId);

            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("{Id} Setting Parent {ParentId}", item.Id, parentId);

            // trashed items are moved by the trashed state handling, not here.
            var canMove = setPathAndLevel is false && item.Trashed is false && parentId != RecycleBinId;
            if (canMove is false || TryMoveItem(item, parentId, options.UserId) is false)
                item.ParentId = parentId;
        }

        if (item.Trashed is false && setPathAndLevel)
        {
            // the following are calculated (not in the file
            // because they might change without this node being saved).
            if (item.Path != nodePath)
            {
                changes.AddUpdate(uSyncConstants.Xml.Path, item.Path, nodePath);

                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("{Id} Setting Path {idPath} was {oldPath}", item.Id, nodePath, item.Path);

                item.Path = nodePath;
            }

            if (item.Level != nodeLevel)
            {
                changes.AddUpdate(uSyncConstants.Xml.Level, item.Level, nodeLevel);

                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("{Id} Setting Level to {Level} was {OldLevel}", item.Id, nodeLevel, item.Level);

                item.Level = nodeLevel;
            }
        }

        var key = node.GetKey();
        if (key != Guid.Empty && item.Key != key)
        {
            changes.AddUpdate(uSyncConstants.Xml.Key, item.Key, key);

            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("{Id} Setting Key {Key}", item.Id, key);

            var oldKey = item.Key;
            SyncKeyHelper.SetKey(item, key, item.Name ?? node.GetAlias());

            // the key isn't changed when key mapping is on.
            if (item.Key == key && item.HasIdentity && options.DoNotSave is false)
                await OnKeyChange(item, oldKey, key);
        }

        var createDate = info.Element("CreateDate").ValueOrDefault(item.CreateDate);
        if (item.CreateDate != createDate)
        {
            changes.AddUpdate("CreateDate", item.CreateDate, createDate);

            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("{id} Setting CreateDate: {createDate}", item.Id, createDate);

            item.CreateDate = createDate;
        }

        changes.AddRange(DeserializeName(item, node, options));

        return changes;
    }

    protected virtual Task OnKeyChange(TObject item, Guid oldKey, Guid newKey)
    {
        // nothing to do here, but subclasses might need to act on key changes.
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("{id} Key changed from {oldKey} to {newKey}", item.Id, oldKey, newKey);

        return Task.CompletedTask;
    }

    protected IEnumerable<uSyncChange> DeserializeName(TObject item, XElement node, SyncSerializerOptions options)
    {
        var nameNode = node.GetNodeNameNode();
        if (nameNode == null) return [];

        var updated = false;
        var changes = new List<uSyncChange>();

        var name = nameNode.GetDefaultName();
        if (name is not null && item.Name != name)
        {
            changes.AddUpdate(uSyncConstants.Xml.Name, item.Name ?? item.Id.ToString(), name);
            updated = true;
            item.Name = name;
        }

        if (nameNode.HasElements && item.ContentType.VariesByCulture())
        {
            var activeCultures = options.GetDeserializedCultures(node);

            foreach (var cultureNode in nameNode.Elements(uSyncConstants.Xml.Name))
            {
                var culture = cultureNode.Attribute("Culture").ValueOrDefault<string?>(null);
                if (string.IsNullOrEmpty(culture)) continue;

                if (activeCultures.IsValid(culture) is false) continue;

                // v14: if the culture is missing we need to add it
                // SetCultureName normalises the casing, so match it here.
                if (item.CultureInfos?.TryGetValue(culture, out var cultureInfo) is false)
                    item.CultureInfos.Add(new ContentCultureInfos(culture.EnsureCultureCode()!));

                var cultureName = cultureNode.ValueOrDefault(string.Empty);
                var currentCultureName = item.GetCultureName(culture) ?? "";
                if (string.IsNullOrEmpty(cultureName) is false
                    && cultureName != currentCultureName)
                {
                    changes.AddUpdate($"Name ({culture})", currentCultureName, cultureName);
                    updated = true;

                    item.SetCultureName(cultureName, culture);
                }

            }
        }

        if (updated) CleanCaches(item.Id);

        return changes;
    }

    protected async Task<Attempt<List<uSyncChange>, string>> DeserializePropertiesAsync(TObject item, XElement node, SyncSerializerOptions options)
    {
        string errors = "";
        List<uSyncChange> changes = [];

        var activeCultures = options.GetDeserializedCultures(node);
        var activeSegments = options.GetDeserializedSegments(node);
        var keepMissingSegments = options.GetSetting(uSyncConstants.DefaultSettings.KeepMissingSegments, uSyncConstants.DefaultSettings.KeepMissingSegments_Default);

        var properties = node.GetPropertiesNode();
        if (properties == null || !properties.HasElements)
            return Attempt.SucceedWithStatus(errors, changes); // new Exception("No Properties in the content node"));

        var defaultLanguageIsoCode = await _languageService.GetDefaultIsoCodeAsync();

        foreach (var property in properties.Elements())
        {
            var alias = property.Name.LocalName;
            if (item.HasProperty(alias))
            {
                var current = item.Properties[alias];
                if (current is null) continue;

                if (logger.IsEnabled(LogLevel.Trace))
                    logger.LogTrace("De-serialize Property {alias} {editorAlias}", alias, current.PropertyType.PropertyEditorAlias);

                var values = property.Elements("Value").ToList();

                foreach (var value in values)
                {
                    // note properties write out 'Culture' not 'Cultures' so we shouldn't use the helper methods here, they break it :( 
                    var culture = value.Attribute("Culture").ValueOrDefault(string.Empty);
                    var segment = await segmentMappers.GetImportSegmentAsync(
                        value.Attribute("Segment").ValueOrDefault(string.Empty)) ?? string.Empty;

                    var propValue = value.ValueOrDefault(string.Empty);

                    if (logger.IsEnabled(LogLevel.Trace))
                        logger.LogTrace("{item} {Property} Culture {Culture} Segment {Segment}", item.Name, alias, culture, segment);

                    try
                    {
                        if (!string.IsNullOrEmpty(segment) && !current.PropertyType.VariesBySegment())
                        {
                            // segments are overrides of the default value, without segment variance there is nothing to override.
                            logger.LogWarning("{item} Property {alias} does not vary by segment, so the value for segment {segment} is not being used", item.Name, alias, segment);
                            continue;
                        }

                        if (!string.IsNullOrEmpty(culture) && activeCultures.IsValid(culture))
                        {
                            //
                            // check the culture is something we should and can be setting.
                            //
                            if (!current.PropertyType.VariesByCulture())
                            {
                                if (logger.IsEnabled(LogLevel.Trace))
                                    logger.LogTrace("Item does not vary by culture - but uSync item file contains culture");

                                // if we get here, then things are wrong, so we will try to fix them.
                                //
                                // if the content config thinks it should vary by culture, but the document type doesn't
                                // then we can check if this is default language, and use that to se the value

                                if (!culture.InvariantEquals(defaultLanguageIsoCode))
                                {
                                    // this culture is not the default for the site, so don't use it to 
                                    // set the single language value.
                                    logger.LogWarning("{item} Culture {culture} in file, but is not default so not being used", item.Name, culture);
                                    continue;
                                }
                                logger.LogWarning("{item} Cannot set value on culture {culture} because it is not available for this property - value in default language will be used", item.Name, culture);
                                culture = string.Empty;
                            }
                            else if (!item.AvailableCultures.InvariantContains(culture))
                            {
                                // this culture isn't one of the ones, that can be set on this language. 
                                logger.LogWarning("{item} Culture {culture} is not one of the available cultures, so we cannot set this value", item.Name, culture);
                                continue;
                            }
                        }
                        else
                        {
                            // no culture, but we have to check, because if the property now varies by culture, this can have a random no-cultured value in it?
                            if (current.PropertyType.VariesByCulture())
                            {

                                if (values.Count == 1)
                                {
                                    // there is only one value - so we should set the default variant with this for consistency?
                                    culture = defaultLanguageIsoCode;

                                    if (logger.IsEnabled(LogLevel.Debug))
                                        logger.LogDebug("Property {Alias} contains a single value that has no culture setting default culture {Culture}", alias, culture);
                                }
                                else
                                {
                                    if (logger.IsEnabled(LogLevel.Debug))
                                        logger.LogDebug("{item} Property {Alias} contains a value that has no culture but this property varies by culture so this value has no effect", item.Name, alias);

                                    continue;
                                }
                            }
                        }

                        // get here ... set the value
                        var itemValue = await GetImportValueAsync(propValue, current.PropertyType, culture, segment, options);
                        var currentValue = item.GetValue(alias, culture, segment);

                        if (ContentSerializerBase<TObject>.IsUpdatedValue(currentValue, itemValue))
                        {
                            changes.AddUpdateJson(alias, currentValue ?? "(null)", itemValue ?? "(null)", $"Property/{alias}");

                            item.SetValue(alias, itemValue,
                                string.IsNullOrEmpty(culture) ? null : culture,
                                string.IsNullOrEmpty(segment) ? null : segment);

                            if (logger.IsEnabled(LogLevel.Debug))
                                logger.LogDebug("Property [{id}] {item} set {alias} value", item.Id, item.Name, alias);
                        }
                    }
                    catch (Exception ex)
                    {
                        // capture here to be less aggressive with failure. 
                        // if one property fails the rest will still go in.
                        logger.LogWarning("{item} Failed to set [{alias}] {propValue} Ex: {Exception}", item.Name, alias, propValue, ex.ToString());
                        errors += $"Failed to set [{alias}] {ex.Message} <br/>";
                    }
                }

                if (!keepMissingSegments)
                    changes.AddRange(RemoveMissingSegmentValues(item, current, await GetFileSegmentValuesAsync(values), activeCultures, activeSegments));
            }
            else
            {
                logger.LogWarning("DeserializeProperties: item {Name} doesn't have property '{alias}' but its in the XML", item.Name, alias);
                errors += $"{item.Name} does not container property {alias}";
                changes.Add(uSyncChange.Warning($"Property/{alias}", alias, $"item {item.Name} does not have a property {alias} but it exists in XML"));
            }
        }

        return Attempt.SucceedWithStatus(errors, changes);
    }

    /// <summary>
    ///  clear any segment values on the item that are not in the file.
    /// </summary>
    /// <remarks>
    ///  segment values are overrides of the default value, so when an override has gone
    ///  from the source we clear it here (the property then falls back to the default value).
    ///  only cultures and segments covered by the file are touched, so partial files stay partial.
    /// </remarks>
    private IEnumerable<uSyncChange> RemoveMissingSegmentValues(TObject item, IProperty current, List<(string Culture, string Segment)> fileValues, IList<string> activeCultures, IList<string> activeSegments)
    {
        if (!current.PropertyType.VariesBySegment()) yield break;

        var missing = current.Values
            .Where(x => !string.IsNullOrEmpty(x.Segment) && x.EditedValue is not null)
            .Where(x => activeSegments.IsValid(x.Segment!) && activeCultures.IsValidOrBlank(x.Culture ?? string.Empty))
            .Where(x => !fileValues.Any(f => f.Segment.InvariantEquals(x.Segment) && f.Culture.InvariantEquals(x.Culture ?? string.Empty)))
            .ToList();

        foreach (var value in missing)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("{item} Property {alias} clearing value for segment {segment} {culture} as it is not in the file", item.Name, current.Alias, value.Segment, value.Culture);

            item.SetValue(current.Alias, null, value.Culture, value.Segment);
            yield return uSyncChange.Delete($"Property/{current.Alias}", current.Alias, value.Segment);
        }
    }

    /// <summary>
    ///  the culture and segment of each segment value in the file, with the segment mapped
    ///  to this site's alias (so it can be compared with the values on the item).
    /// </summary>
    private async Task<List<(string Culture, string Segment)>> GetFileSegmentValuesAsync(List<XElement> values)
    {
        var fileValues = new List<(string Culture, string Segment)>();
        foreach (var value in values)
        {
            var segment = value.Attribute("Segment").ValueOrDefault(string.Empty);
            if (string.IsNullOrEmpty(segment)) continue;

            fileValues.Add((
                value.Attribute("Culture").ValueOrDefault(string.Empty),
                await segmentMappers.GetImportSegmentAsync(segment) ?? segment));
        }
        return fileValues;
    }

    /// <summary>
    ///  Things most 'IContentBase' serializers need (ones that have trash anyway).
    /// </summary>
    protected async Task<List<uSyncChange>> DeserializeSecondPassSharedAsync(TObject item, XElement node, SyncSerializerOptions options,
        string trashedRelationAlias)
    {
        var details = new List<uSyncChange>();

        // move trashed state to second pass, as the item needs an Id for the relation to work. 
        details.AddNotNull(await DeserializeTrashed(node, item, trashedRelationAlias));

        // move sort to second pass, as if we attempt to set this 
        // on a brand new item, it doesn't get set. 
        // doing it on second pass ensures it gets set on the item
        // after it has been saved by umbraco. 
        if (!options.GetSetting<bool>(
            uSyncConstants.DefaultSettings.IgnoreSortOrder,
            uSyncConstants.DefaultSettings.IgnoreSortOrder_Default))
        {
            var sortOrder = node.Element(uSyncConstants.Xml.Info)?.Element(uSyncConstants.Xml.SortOrder).ValueOrDefault(-1) ?? -1;
            details.AddNotNull(HandleSortOrder(item, sortOrder));
        }

        return details;
    }

    /// <summary>
    ///  compares to object values to see if they are the same. 
    /// </summary>
    /// <remarks>
    ///   Object.Equals will check nulls, and object values. but 
    ///   the value from the XML will not be coming back as the 
    ///   same type as that in the object (if its set). 
    ///   
    ///   So we attempt to convert to the type stored in the current
    ///   value, and then compare that. which gets us a better check.
    /// </remarks>
    private static bool IsUpdatedValue(object? current, object? newValue)
    {
        if (Object.Equals(current, newValue)) return false;

        // different types? 
        if (current != null && newValue != null && current.GetType() != newValue.GetType())
        {
            var currentType = current.GetType();
            if (newValue.TryGetValueAs(currentType, out var converted))
                return !current.Equals(converted);
        }

        return true;
    }

    protected uSyncChange? HandleSortOrder(TObject item, int sortOrder)
    {
        if (sortOrder != -1 && item.SortOrder != sortOrder)
        {
            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("{id} Setting Sort Order {sortOrder}", item.Name ?? item.Key.ToString(), sortOrder);

            var currentSortOrder = item.SortOrder;
            item.SortOrder = sortOrder;

            return uSyncChange.Update(uSyncConstants.Xml.SortOrder, uSyncConstants.Xml.SortOrder, currentSortOrder, sortOrder);
        }

        return null;
    }

    protected virtual void MoveToRecycleBin(TObject item) { }
    protected virtual void SetTrashed(TObject item) { }
    protected virtual void MoveItem(TObject item, int parentId) { }

    /// <summary>
    ///  Move an existing item to a new parent using the service, so its descendants move too.
    /// </summary>
    /// <remarks>
    ///  Called before the properties are deserialized, so the move's save only carries the
    ///  parent change and the later save of the properties is a normal save.
    /// </remarks>
    /// <returns>true if the item was moved, false if the caller should just set the ParentId.</returns>
    protected virtual bool TryMoveItem(TObject item, int parentId, int userId) => false;

    protected virtual TObject? GetByKey(Guid id) => default;

    protected async Task<uSyncChange?> DeserializeTrashed(XElement node, TObject item, string relationAlias)
    {
        var info = node.Element(uSyncConstants.Xml.Info);
        if (info is null) return null;

        var trashed = info.Element(uSyncConstants.Xml.Trashed).ValueOrDefault(false);
        var restoreParent = info.Element(uSyncConstants.Xml.Trashed)?
            .Attribute(uSyncConstants.Xml.Parent)
            .ValueOrDefault(Guid.Empty) ?? Guid.Empty;

        return await HandleTrashedState(item, trashed, restoreParent, relationAlias);
    }

    protected virtual Task<uSyncChange?> HandleTrashedState(TObject item, bool trashed, Guid restoreParent, string relationAlias)
    {
        if (!trashed && item.Trashed)
        {
            // if the item is trashed, then the change of it's parent 
            // should restore it (as long as we do a move!)

            var restoreParentId = GetRelationParentId(item, restoreParent, relationAlias);
            MoveItem(item, restoreParentId);

            // clean out any relations for this item (some versions of Umbraco don't do this on a Move)
            CleanRelations(item, relationAlias);

            return Task.FromResult<uSyncChange?>(uSyncChange.Update("Restored", item.Name ?? item.Id.ToString(), "Recycle Bin", restoreParent.ToString()));

        }
        else if (trashed && !item.Trashed)
        {
            // not already in the recycle bin?
            if (item.ParentId > Constants.System.RecycleBinContent)
            {
                // clean any relations that may be there (stops an error)
                CleanRelations(item, relationAlias);

                // move to the recycle bin    
                MoveToRecycleBin(item);
            }
            else
            {
                // on first import the item might be in the recycle bin, but not marked as trash.
                // but one does not simple set 'trashed' on a content item.
                SetTrashed(item);

                AddRelation(relationAlias, restoreParent, item.Id);
            }

            return Task.FromResult<uSyncChange?>(uSyncChange.Update("Moved to Bin", item.Name ?? item.Id.ToString(), "", "Recycle Bin"));
        }

        return Task.FromResult<uSyncChange?>(null);

    }

    protected async Task<string> GetExportValueAsync(object? value, IPropertyType propertyType, string culture, string segment)
    {
        if (value is null) return string.Empty;

        // this is where the mapping magic will happen. 
        // at the moment there are no value mappers, but if we need
        // them they plug in as ISyncMapper things
        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Getting ExportValue [{PropertyEditorAlias}]", propertyType.PropertyEditorAlias);

        var exportValue = await syncMappers.GetExportValueAsync(value, propertyType.PropertyEditorAlias);

        // TODO: in a perfect world, this is the best answer, don't escape any buried JSON in anything
        // but there might be a couple of property value converters that don't like their nested JSON
        // to not be escaped so we would need to do proper testing. 
        if (exportValue.TryParseToJsonNode(out var jsonNode) is true && jsonNode is not null)
        {
            return jsonNode.SerializeJsonNode() ?? string.Empty;
        }

        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Export Value {PropertyEditorAlias} {exportValue}", propertyType.PropertyEditorAlias, exportValue ?? string.Empty);

        return exportValue ?? string.Empty;
    }

    protected async Task<object?> GetImportValueAsync(string value, IPropertyType propertyType, string culture, string segment, SyncSerializerOptions options)
    {
        // this is where the mapping magic will happen. 
        // at the moment there are no value mappers, but if we need
        // them they plug in as ISyncMapper things
        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Getting ImportValue [{PropertyEditorAlias}]", propertyType.PropertyEditorAlias);

        var importValue = await syncMappers.GetImportValueAsync(value, propertyType, options);

        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Import Value {PropertyEditorAlias} {importValue}", propertyType.PropertyEditorAlias, importValue);

        return importValue;
    }

    /// <summary>
    ///  validate that the node is valid
    /// </summary>
    public override bool IsValid(XElement node)
         => node != null
            && node.GetAlias() != null
            && node.Element(uSyncConstants.Xml.Info) != null;

    // these are the functions using the simple 'getItem(alias)' 
    // that we cannot use for content/media trees.
    protected override Task<Attempt<TObject?>> FindOrCreateAsync(XElement node)
        => FindOrCreateAsync(node, new SyncSerializerOptions());

    protected async Task<Attempt<TObject?>> FindOrCreateAsync(XElement node, SyncSerializerOptions options)
    {
        var item = await FindItemAsync(node);
        if (item is not null)
            return Attempt.Succeed(item);

        var alias = node.GetAlias();

        var parentKey = node.GetParentKey();

        var parent = default(TObject);

        if (parentKey != Guid.Empty)
        {
            parent = await FindItemAsync(parentKey);

            // look for an existing item with the same name under the parent - unless this
            // import created the parent, then any children it has were also created by this
            // import and would have been found by their key above.
            if (parent is not null && WasCreatedThisImport(parentKey) is false)
            {
                item = await FindItemAsync(alias, parent);
                if (item is not null)
                    return Attempt.Succeed(item);
            }
        }

        // create
        var contentTypeAlias = node.Element(uSyncConstants.Xml.Info)?
            .Element("ContentType").ValueOrDefault(node.Name.LocalName) ?? node.Name.LocalName;

        var attempt = await CreateItemAsync(new ContentItemCreationOptions
        {
            Alias = alias,
            Parent = parent,
            ContentTypeAlias = contentTypeAlias,
            Node = node,
        }, options);

        var key = node.GetKey();
        if (attempt.Success && key != Guid.Empty)
            _createdKeys?.TryAdd(key, 0);

        return attempt;
    }

    protected virtual Task<Attempt<TObject?>> CreateItemAsync(ContentItemCreationOptions creation, SyncSerializerOptions options)
        => CreateItemAsync(creation.Alias, creation.Parent, creation.ContentTypeAlias);

    protected override string GetItemBaseType(XElement node)
        => node.Name.LocalName;

    public virtual string GetItemPath(TObject item) => GetFriendlyPath(item.Path);

    /// <summary>
    ///  Get the friendly path for an item, leaning on our internal cache
    ///  as best we can.
    /// </summary>
    /// <remarks>
    ///  The path is a list of ids, e.g -1,1024,1892,2094,4811
    ///  
    ///  for speed we cache path lookups so we don't have to do them again, 
    ///  (e.g -1,1024,1892) - 
    ///  
    ///  so when we get a path from a node, we want to find the largest 
    ///  string of ids that is cached, and then we will have to lookup 
    ///  the remainder, 
    ///  
    ///  we use to do this by recursing down, but entityService.GetAll is 
    ///  faster then individual calls to Get - so its quicker to do it
    ///  in a batch, as long as we don't ask for the ones we already know 
    ///  about. 
    /// </remarks>
    private string GetFriendlyPath(string path)
    {
        try
        {
            var ids = path.ToDelimitedList().Select(x => int.Parse(x, CultureInfo.InvariantCulture));
            var lookups = new List<int>();
            var friendlyPath = "";

            foreach (var id in ids.Where(x => x != -1))
            {
                var cachedItem = GetCachedName(id);
                if (cachedItem == null)
                {
                    lookups.Add(id);
                    friendlyPath += $"/[{id}]";
                }
                else
                {
                    friendlyPath += "/" + cachedItem.Name?.ToSafeAlias(shortStringHelper) ?? "";
                }
            }

            List<UmbracoObjectTypes> objectTypes = [this.umbracoObjectType];
            if (this.containerType != UmbracoObjectTypes.Unknown)
                objectTypes.Add(this.containerType);

            var items = syncMappers.EntityCache.GetAll([.. objectTypes], [.. lookups]);
            // var items = entityService.GetAll(this.umbracoObjectType, lookups.ToArray());
            foreach (var item in items)
            {
                AddToNameCache(item.Id, item.Key, item.Name ?? item.Id.ToString());
                friendlyPath = friendlyPath.Replace($"[{item.Id}]",
                    (item.Name ?? item.Id.ToString()).ToSafeAlias(shortStringHelper));
            }

            // some paths contain ids for items that are not of our object type
            // (e.g a blueprint's parent can be a DocumentBlueprintContainer, not
            // a DocumentBlueprint) - so for anything still unresolved, fall back
            // to an untyped lookup rather than leaving the raw id in the path.
            var unresolvedIds = lookups.Where(id => items.All(x => x.Id != id));
            foreach (var id in unresolvedIds)
            {
                var entity = syncMappers.EntityCache.GetEntity(id);
                if (entity == null) continue;

                AddToNameCache(entity.Id, entity.Key, entity.Name ?? entity.Id.ToString());
                friendlyPath = friendlyPath.Replace($"[{entity.Id}]",
                    (entity.Name ?? entity.Id.ToString()).ToSafeAlias(shortStringHelper));
            }

            return friendlyPath;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to parse path {path}", path);
            return path;
        }
    }

    /// <summary>
    ///  can deletes of this item type go to the recycle bin? (blueprints can't)
    /// </summary>
    protected virtual bool CanMoveToRecycleBin => true;

    /// <summary>
    ///  with the MoveToRecycleBin setting on, a delete moves the item to the recycle bin.
    /// </summary>
    /// <remarks>
    ///  a delete of an item that was in the recycle bin on the source (RecycleBin="Delete")
    ///  is always a real delete, so emptying the bin on one site empties it on the other.
    /// </remarks>
    protected override async Task<SyncAttempt<TObject>> ProcessDeleteAsync(XElement node, Guid key, string alias, SyncSerializerOptions options)
    {
        if (DeleteMovesToRecycleBin(node, options) is false)
            return await base.ProcessDeleteAsync(node, key, alias, options);

        var item = await FindItemAsync(key);
        if (item is null || item.Trashed)
            return SyncAttempt<TObject>.Succeed(alias, ChangeType.NoChange);

        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("Moving {alias} to the recycle bin", alias);

        // clear any old restore relation first, as HandleTrashedState does (stops an error).
        if (string.IsNullOrWhiteSpace(relationAlias) is false)
            CleanRelations(item, relationAlias);

        if (TryMoveToRecycleBin(item) is false)
            return SyncAttempt<TObject>.Fail(alias, ChangeType.Fail, "Failed to move the item to the recycle bin");

        return SyncAttempt<TObject>.Succeed(alias, ChangeType.Delete, "Moved to the recycle bin");
    }

    /// <summary>
    ///  move an item to the recycle bin, returning false when the move fails or is cancelled.
    /// </summary>
    /// <remarks>
    ///  calls <see cref="MoveToRecycleBin(TObject)"/> by default, which can't report a failure.
    /// </remarks>
    protected virtual bool TryMoveToRecycleBin(TObject item)
    {
        MoveToRecycleBin(item);
        return true;
    }

    private static bool IsDeleteFromRecycleBin(XElement node)
        => uSyncConstants.Xml.RecycleBinDelete.Equals(
            node.Attribute(uSyncConstants.Xml.RecycleBin)?.Value, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///  will importing this delete move the item to the recycle bin (rather than delete it)?
    /// </summary>
    private bool DeleteMovesToRecycleBin(XElement node, SyncSerializerOptions options)
        => CanMoveToRecycleBin
            && IsDeleteFromRecycleBin(node) is false
            && options.GetSetting(uSyncConstants.DefaultSettings.MoveToRecycleBin, uSyncConstants.DefaultSettings.MoveToRecycleBin_Default);

    /// <summary>
    ///  a delete that moves the item to the recycle bin is no change when the item is already
    ///  in the bin, the same as the import (otherwise reports show the delete every time).
    /// </summary>
    public override async Task<ChangeType> IsCurrentAsync(XElement node, XElement? current, SyncSerializerOptions options)
    {
        if (current is not null
            && node.IsEmptyItem()
            && node.GetEmptyAction() == SyncActionType.Delete
            && DeleteMovesToRecycleBin(node, options)
            && current.Element(uSyncConstants.Xml.Info)?.Element("Trashed").ValueOrDefault(false) is true)
            return ChangeType.NoChange;

        return await base.IsCurrentAsync(node, current, options);
    }

    public override async Task<SyncAttempt<XElement>> SerializeEmptyAsync(TObject item, SyncActionType change, string alias)
    {
        var attempt = await base.SerializeEmptyAsync(item, change, alias);
        if (attempt.Success && attempt.Item is not null)
        {
            attempt.Item.Add(new XAttribute(uSyncConstants.Xml.Level, GetLevel(item)));

            // a delete of an item in the recycle bin is a delete from the bin, (e.g emptying it).
            // it carries the itemType, so it can be imported from somewhere the handler
            // isn't worked out from the folder (e.g a sync pack).
            if (change == SyncActionType.Delete && item.Trashed)
            {
                attempt.Item.SetAttributeValue(uSyncConstants.Xml.RecycleBin, uSyncConstants.Xml.RecycleBinDelete);
                attempt.Item.SetAttributeValue(uSyncConstants.Xml.ItemType, ItemType);
            }
        }
        return attempt;
    }

    #region Finders 
    // Finders - used on importing, getting things that are already there (or maybe not)

    public override async Task<TObject?> FindItemAsync(XElement node)
    {
        var (key, alias) = FindKeyAndAlias(node);
        if (key != Guid.Empty)
        {
            var item = await FindItemAsync(key);
            if (item != null) return item;
        }

        // else by level 
        var parentKey = node.Attribute(uSyncConstants.Xml.Parent).ValueOrDefault(Guid.Empty);
        if (parentKey != Guid.Empty)
        {
            var item = await FindItemAsync(alias, parentKey);
            if (item != null)
                return item;
        }

        // if we get here, we could try for parent alias, alias ??
        // (really we would need full path e.g home/blog/2019/posts/)
        return default;
    }

    /// <summary>
    ///  content is matched by name under its parent (as when importing).
    /// </summary>
    public override async Task<TObject?> FindItemByNameAsync(XElement node)
    {
        var parentKey = node.Element(uSyncConstants.Xml.Info)
            ?.Element(uSyncConstants.Xml.Parent)
            ?.Attribute(uSyncConstants.Xml.Key)
            .ValueOrDefault(Guid.Empty) ?? Guid.Empty;

        if (parentKey == Guid.Empty) return default;

        var parent = await FindItemAsync(parentKey);
        if (parent is null) return default;

        return await FindItemAsync(node.GetAlias(), parent);
    }

    public override Task<TObject?> FindItemAsync(string alias)
    {
        // For content based items we can't reliably do this - because names can be the same
        // across the content tree. but we should have overridden all classes that call this 
        // function above.
        return Task.FromResult<TObject?>(default);
    }

    protected virtual async Task<TObject?> FindItemAsync(string alias, Guid parentKey)
    {
        var parentItem = await FindItemAsync(parentKey);
        if (parentItem != null)
        {
            return await FindItemAsync(alias, parentItem);
        }
        else if (parentKey == Guid.Empty)
        {
            return await FindAtRootAsync(alias);
        }

        return default;
    }

    protected virtual async Task<TObject?> FindItemAsync(string alias, TObject? parent)
    {
        var folderType = this.containerType != UmbracoObjectTypes.Unknown ? this.containerType : this.umbracoObjectType;

        if (parent != null)
        {
            var children = entityService.GetChildren(parent.Id, folderType);
            var child = children.FirstOrDefault(x => x.Name?.ToSafeAlias(shortStringHelper)?.InvariantEquals(alias) is true);
            if (child != null)
                return await FindItemAsync(child.Key);
        }
        else
        {
            return await FindAtRootAsync(alias);
        }

        return default;
    }

    protected abstract Task<TObject?> FindAtRootAsync(string alias);

    public override string ItemAlias(TObject item)
        => item.Name ?? item.Id.ToString();

    protected virtual async Task<SyncParentItem?> FindItemAsParent(Guid key)
    {
        var item = await FindItemAsync(key);
        return item == null ? null : new SyncParentItem
        {
            Id = item.Id,
            Key = item.Key,
            Name = item.Name ?? item.Id.ToString(),
            Path = item.Path,
            Level = item.Level
        };
    }

    protected async Task<SyncParentItem?> FindParentAsync(XElement node, bool searchByAlias = false)
    {
        var item = default(TObject);

        if (node == null) return default;

        var key = node.Attribute(uSyncConstants.Xml.Key).ValueOrDefault(Guid.Empty);
        if (key != Guid.Empty)
        {
            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("Looking for Parent by Key {Key}", key);

            var parentItem = await FindItemAsParent(key);
            if (parentItem != null) return new SyncParentItem
            {
                Id = parentItem.Id,
                Key = parentItem.Key,
                Name = parentItem.Name ?? parentItem.Id.ToString(),
                Path = parentItem.Path,
                Level = parentItem.Level
            };
        }

        if (item == null && searchByAlias)
        {
            var alias = node.ValueOrDefault(string.Empty);

            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("Looking for Parent by Alias {Alias}", alias);

            if (!string.IsNullOrEmpty(alias))
            {
                item = await FindItemAsync(node.ValueOrDefault(alias));
            }
        }

        return item is null ? null : new SyncParentItem
        {
            Id = item.Id,
            Key = item.Key,
            Name = item.Name ?? item.Id.ToString(),
            Path = item.Path,
            Level = item.Level
        };
    }

    protected async Task<SyncParentItem?> FindParentByPathAsync(string path, bool failIfNotExact = false)
    {
        // logger.Debug(serializerType, "Looking for Parent by path {Path}", path);
        var folders = path.ToDelimitedList("/").ToList();
        var item = await FindByPathAsync(folders.Take(folders.Count - 1), failIfNotExact);
        return item == null ? null : new SyncParentItem
        {
            Id = item.Id,
            Key = item.Key,
            Name = item.Name ?? item.Id.ToString(),
            Path = item.Path
        };
    }

    protected async Task<TObject?> FindByPathAsync(IEnumerable<string> folders, bool failIfNotExact)
    {
        var item = default(TObject);
        foreach (var folder in folders)
        {
            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("Looking for Item in folder {folder}", folder);

            var next = await FindItemAsync(folder, item);
            if (next == null)
            {
                // if we get lost 1/2 way we are returning that as the path? which would put us in an odd place?
                if (logger.IsEnabled(LogLevel.Trace))
                    logger.LogTrace("Didn't find {folder} returning last found Parent", folder);

                // if we don't fail on exact this is OK, 
                // else its not - so we haven't 'found' the right place.
                return !failIfNotExact ? item : default;
            }

            item = next;
        }

        if (item == null)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Parent not found in the path");
        }
        else
        {
            if (logger.IsEnabled(LogLevel.Trace))
                logger.LogTrace("Parent Item Found {Name} {id}", item.Name, item.Id);
        }

        return item;
    }

    #endregion

    /// <summary>
    ///  will check the XML to see if the specified parent exists in umbraco
    /// </summary>
    /// <remarks>
    ///  Will first look for the parent based on the key, if this fails
    ///  we look based on friendly path, which might help.
    /// </remarks>
    protected override async Task<bool> HasParentItemAsync(XElement node)
    {
        var parentNode = node.GetParentNode();
        if (parentNode == null) return true;
        if (parentNode.GetKey() == Guid.Empty) return true;

        var parent = await FindParentAsync(parentNode, false);
        if (parent == null)
        {
            var friendlyPath = node.GetPath();
            if (!string.IsNullOrWhiteSpace(friendlyPath))
            {
                parent = await FindParentByPathAsync(friendlyPath, true);
            }
        }

        return parent != null;
    }

    private void CleanCaches(int id)
    {
        if (logger.IsEnabled(LogLevel.Trace))
            logger.LogTrace("Cleaning name cache for id {id}", id);
    }

    protected CachedName? GetCachedName(int id)
              => syncMappers.EntityCache.GetName(id);

    protected void AddToNameCache(int id, Guid key, string name)
        => syncMappers.EntityCache.AddName(id, key, name);

    /// <summary>
    ///  Remove relations from the 'OnDelete' relation tables. 
    /// </summary>
    /// <remarks>
    ///  While we do move the content/media back, it doesn't always clean the relations table.
    /// </remarks>
    protected void CleanRelations(TObject item, string relationType)
    {
        try
        {
            // clean them up here.
            var deleteRelations = relationService.GetByChild(item, relationType);
            if (deleteRelations.Any())
            {
                foreach (var deleteRelation in deleteRelations)
                {
                    relationService.Delete(deleteRelation);
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Error cleaning up relations: {id}", item.Id);
        }
    }

    /// <summary>
    /// Adds a relation for the given item. If the relation already exists, it is not added again.
    /// </summary>
    private void AddRelation(string relationAlias, Guid parentKey, int childId)
    {
        var existing = relationService.GetByChildId(childId, relationAlias);
        if (existing.Any()) return;

        var parent = GetByKey(parentKey);
        if (parent != null && childId > 0)
            relationService.Relate(parent.Id, childId, relationAlias);
    }

    protected int GetRelationParentId(TObject item, Guid restoreParentKey, string relationType)
    {
        var parentId = -1;
        try
        {
            var deleteRelations = relationService.GetByChild(item, relationType);
            if (deleteRelations.Any())
                parentId = deleteRelations.FirstOrDefault()?.ParentId ?? -1;

            if (parentId != -1) return parentId;
            return restoreParentKey == Guid.Empty ? -1 : entityService.Get(restoreParentKey)?.Id ?? -1;
        }
        catch (Exception ex)
        {
            // unable to find an existing delete relation.
            logger.LogWarning(ex, "Error finding restore relation");
        }

        return -1;

    }

    private List<string> GetExcludedProperties(SyncSerializerOptions options)
    {
        List<string> exclude = [.. dontSerialize];

        var excludeOptions = options.GetSetting<string>(uSyncConstants.DefaultSettings.DoNotSerialize,
            uSyncConstants.DefaultSettings.DoNotSerialize_Default);

        if (!string.IsNullOrWhiteSpace(excludeOptions))
            exclude.AddRange(excludeOptions.ToDelimitedList());

        return exclude;
    }

    private static readonly ConcurrentDictionary<string, Regex> _excludedPropertyPatterns = new();

    private Regex? GetExcludedPropertiesPattern(SyncSerializerOptions options)
    {
        string pattern = options.GetSetting<string>(uSyncConstants.DefaultSettings.DoNotSerializePattern, uSyncConstants.DefaultSettings.DoNotSerializePattern_Default);
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }

        try
        {
            // the pattern comes from config, so it is the same for every item we serialize,
            // building it once saves re-parsing the pattern for each content item.
            return _excludedPropertyPatterns.GetOrAdd(pattern, p => new Regex(p));
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning("Unable to parse pattern '{pattern}' from '{settingsKey}' as Regex. {error}. Pattern will not be considered.", pattern,
                    uSyncConstants.DefaultSettings.DoNotSerializePattern, ex.Message);
            return null;
        }
    }

    /// <summary>`
    ///  find the item by id, (we really don't want to do this, but parents are only stored in content by id).
    /// </summary>
    protected abstract Task<SyncParentItem?> FindParentByIdAsync(int id);
}

public class ContentItemCreationOptions
{
    public required string Alias { get; set; }
    public ITreeEntity? Parent { get; set; }
    public required string ContentTypeAlias { get; set; }
    public required XElement Node { get; set; }
}