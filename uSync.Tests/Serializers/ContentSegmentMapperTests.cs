using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;

using Microsoft.Extensions.Configuration;

using NUnit.Framework;

using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Infrastructure.Migrations.Upgrade.V_15_0_0.LocalLinks;
using Umbraco.Cms.Tests.Common.Testing;
using Umbraco.Cms.Tests.Integration.Testing;

using uSync.BackOffice;
using uSync.Core;
using uSync.Core.Mapping;
using uSync.Core.Serialization;

using UmbConstants = Umbraco.Cms.Core.Constants;

namespace uSync.Tests.Serializers;

/// <summary>
///  a mapper that writes the site segment 'test_1' to files as 'test_key'.
/// </summary>
public class TestSegmentMapper : ISyncSegmentMapper
{
    public bool IsMapper(string segment) => segment.StartsWith("test_");

    public Task<string> GetExportSegmentAsync(string segment)
        => Task.FromResult(segment == "test_1" ? "test_key" : segment);

    public Task<string> GetImportSegmentAsync(string segment)
        => Task.FromResult(segment == "test_key" ? "test_1" : segment);
}

[TestFixture]
[UmbracoTest(Database = UmbracoTestOptions.Database.NewSchemaPerTest)]
public class ContentSegmentMapperTests : UmbracoIntegrationTest
{
    protected override void SetUpTestConfiguration(IConfigurationBuilder configBuilder)
    {
        base.SetUpTestConfiguration(configBuilder);
        configBuilder.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Tests:Database:DatabaseType"] = "Sqlite",
            ["Tests:Database:PrepareThreadCount"] = "1",
            ["Tests:Database:SchemaDatabaseCount"] = "1",
            ["Tests:Database:EmptyDatabasesCount"] = "0"
        });
    }

    protected override void CustomTestSetup(IUmbracoBuilder builder)
    {
        new ConvertLocalLinkComposer().Compose(builder);

        builder.AdduSync(settings =>
        {
            settings.ExportAtStartup = "None";
            settings.ExportOnSave = "None";
            settings.ImportAtStartup = "None";
            settings.BackgroundStartup = false;
        });

        builder.WithCollectionBuilder<SyncSegmentMapperCollectionBuilder>()
            .Add<TestSegmentMapper>();
    }

    private ISyncSerializer<IContent> Serializer
        => GetRequiredService<SyncSerializerCollection>().GetSerializer<IContent>("ContentSerializer");

    private IContentService ContentService => GetRequiredService<IContentService>();

    private IContent CreateSegmentedContent()
    {
        var shortStringHelper = GetRequiredService<IShortStringHelper>();
        var contentType = new ContentType(shortStringHelper, -1)
        {
            Alias = "segmentPage",
            Name = "Segment Page",
            Variations = ContentVariation.Segment
        };
        contentType.AddPropertyType(new PropertyType(shortStringHelper, "Umbraco.TextBox", ValueStorageType.Nvarchar, "title")
        {
            Name = "Title",
            Variations = ContentVariation.Segment,
            DataTypeId = UmbConstants.DataTypes.Textbox
        });
        GetRequiredService<IContentTypeService>().Save(contentType);

        var content = ContentService.Create("page", -1, contentType);
        content.SetValue("title", "default");
        content.SetValue("title", "mapped", segment: "test_1");
        content.SetValue("title", "unmapped", segment: "other");
        ContentService.Save(content);
        return content;
    }

    private static string[] Segments(XElement node)
        => [.. node.Descendants("Value").Attributes("Segment").Select(x => x.Value).Order()];

    private async Task<XElement> Export(IContent content)
        => (await Serializer.SerializeAsync(content, new SyncSerializerOptions())).Item;

    [Test]
    public async Task Export_MappedSegment_WritesPortableAlias()
    {
        var node = await Export(CreateSegmentedContent());

        Assert.That(Segments(node), Is.EqualTo(new[] { "other", "test_key" }));
    }

    [Test]
    public async Task Import_PortableAlias_SetsSiteSegment()
    {
        var content = CreateSegmentedContent();
        var node = await Export(content);

        content.SetValue("title", "stale", segment: "test_1");
        ContentService.Save(content);

        var attempt = await Serializer.DeserializeAsync(node, new SyncSerializerOptions(SerializerFlags.Force));

        var reloaded = ContentService.GetById(content.Key)!;
        Assert.Multiple(() =>
        {
            Assert.That(attempt.Success, Is.True);
            Assert.That(reloaded.GetValue<string>("title", segment: "test_1"), Is.EqualTo("mapped"));
            Assert.That(reloaded.GetValue<string>("title", segment: "test_key"), Is.Null);
            Assert.That(reloaded.GetValue<string>("title", segment: "other"), Is.EqualTo("unmapped"));
            Assert.That(reloaded.GetValue<string>("title"), Is.EqualTo("default"));
        });
    }

    [Test]
    public async Task IsCurrent_UnchangedContent_ReportsNoChange()
    {
        // the unsaved item holds its segments in a different order to the database.
        var node = await Export(CreateSegmentedContent());

        var change = await Serializer.IsCurrentAsync(node, new SyncSerializerOptions());

        Assert.That(change, Is.EqualTo(ChangeType.NoChange));
    }

    [Test]
    public async Task Export_SortsSegmentsByFileAlias()
    {
        // on the site test_1 sorts before test_b, in the file test_b sorts before test_key.
        var content = CreateSegmentedContent();
        content.SetValue("title", "b", segment: "test_b");
        ContentService.Save(content);

        var node = await Export(content);

        Assert.That(node.Descendants("Value").Select(x => x.Attribute("Segment")?.Value ?? ""),
            Is.EqualTo(new[] { "", "other", "test_b", "test_key" }));
    }
}

[TestFixture]
public class SyncSegmentMapperCollectionTests
{
    private static SyncSegmentMapperCollection WithTestMapper()
        => new(() => [new TestSegmentMapper()]);

    [TestCase(null)]
    [TestCase("")]
    [TestCase("test_1")]
    [TestCase("anything")]
    public async Task Empty_PassesSegmentsThrough(string? segment)
    {
        var exported = await SyncSegmentMapperCollection.Empty.GetExportSegmentAsync(segment);
        var imported = await SyncSegmentMapperCollection.Empty.GetImportSegmentAsync(segment);

        Assert.Multiple(() =>
        {
            Assert.That(exported, Is.EqualTo(segment));
            Assert.That(imported, Is.EqualTo(segment));
        });
    }

    [Test]
    public async Task Mapper_RoundTripsSegment()
    {
        var mappers = WithTestMapper();

        var exported = await mappers.GetExportSegmentAsync("test_1");
        var imported = await mappers.GetImportSegmentAsync("test_key");

        Assert.Multiple(() =>
        {
            Assert.That(exported, Is.EqualTo("test_key"));
            Assert.That(imported, Is.EqualTo("test_1"));
        });
    }

    [Test]
    public async Task Mapper_LeavesUnhandledSegmentsAlone()
    {
        var mappers = WithTestMapper();

        var exported = await mappers.GetExportSegmentAsync("other");
        var imported = await mappers.GetImportSegmentAsync("test_unknown");

        Assert.Multiple(() =>
        {
            Assert.That(exported, Is.EqualTo("other"));
            Assert.That(imported, Is.EqualTo("test_unknown"));
        });
    }

    private class BlankMapper : ISyncSegmentMapper
    {
        public bool IsMapper(string segment) => true;
        public Task<string> GetExportSegmentAsync(string segment) => Task.FromResult(string.Empty);
        public Task<string> GetImportSegmentAsync(string segment) => Task.FromResult(string.Empty);
    }

    [Test]
    public async Task Mapper_ReturningBlank_KeepsSegment()
    {
        var mappers = new SyncSegmentMapperCollection(() => [new BlankMapper()]);

        Assert.That(await mappers.GetExportSegmentAsync("seg"), Is.EqualTo("seg"));
    }
}
