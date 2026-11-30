using NUnit.Framework;

using uSync.BackOffice.Extensions;
using uSync.BackOffice.SyncHandlers.Models;

namespace uSync.Tests.Extensions;

[TestFixture]
public class HandlerActionParseTests
{
    [TestCase("Report", HandlerActions.Report)]
    [TestCase("Import", HandlerActions.Import)]
    public void TryParseAction_DefinedAction_Parses(string value, HandlerActions expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(HandlerActions.TryParseAction(value, out var action), Is.True);
            Assert.That(action, Is.EqualTo(expected));
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("report")]
    [TestCase("1")]
    [TestCase("99")]
    [TestCase(" Report")]
    [TestCase("Report,Import")]
    [TestCase("Report\nFake log line")]
    public void TryParseAction_UnknownAction_Fails(string? value)
        => Assert.That(HandlerActions.TryParseAction(value, out _), Is.False);
}
