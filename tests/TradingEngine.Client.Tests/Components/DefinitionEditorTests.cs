using AngleSharp.Dom;
using Bunit;
using TradingEngine.Client.Components;
using TradingEngine.Client.Models;

namespace TradingEngine.Client.Tests.Components;

[TestFixture]
public sealed class DefinitionEditorTests
{
    [Test]
    public async Task ValidateBounds_TwoFailedComparisons_LinksBothPairsAndFocusesLower()
    {
        using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        DefinitionEditModel model = DefinitionEditModel.Empty();
        model.AddSupportZone();
        ZoneEditModel zone = model.SupportZones.Single();
        zone.Id = "example-support";
        zone.Lower = 495m;
        zone.Level = 5.00m;
        zone.Upper = 5.00m;
        model.AddResistanceZone();
        ZoneEditModel valid = model.ResistanceZones.Single();
        valid.Lower = 1m;
        valid.Level = 2m;
        valid.Upper = 3m;
        IRenderedComponent<DefinitionEditor> cut = ctx.Render<DefinitionEditor>(
            parameters => parameters.Add(component => component.Model, model));

        bool accepted = await cut.InvokeAsync(() => cut.Instance.ValidateBounds());

        Assert.That(accepted, Is.False);
        Assert.That(cut.FindAll("input[aria-invalid=true]"), Has.Count.EqualTo(3));
        Assert.That(cut.FindAll("[role=alert] li"), Has.Count.EqualTo(2));
        Assert.That(cut.FindAll(".te-zone-errors p").Select(item => item.TextContent),
            Is.EqualTo(new[] { "Support zone example-support: Lower (495) must be less than Level (5.00).",
                "Support zone example-support: Level (5.00) must be less than Upper (5.00)." }));
        IElement level = cut.Find($"#{zone.FieldId(nameof(zone.Level))}");
        string[] descriptions = level.GetAttribute("aria-describedby")!.Split(' ');
        Assert.That(descriptions.Select(id => cut.Find($"#{id}").TagName), Is.EqualTo(new[] { "P", "P" }));
        Assert.That(ctx.JSInterop.Invocations.Last().Arguments[0], Is.EqualTo($"#{zone.FieldId(nameof(zone.Lower))}"));
        IElement link = cut.FindAll("[role=alert] a").Last();
        link.Click();
        Assert.That(ctx.JSInterop.Invocations.Last().Arguments[0], Is.EqualTo(link.GetAttribute("href")));

        cut.Find($"#{zone.FieldId(nameof(zone.Lower))}").Input("4.95");
        Assert.That(cut.FindAll("[role=alert] li"), Has.Count.EqualTo(1));
        cut.Find($"#{zone.FieldId(nameof(zone.Upper))}").Input("5.05");
        Assert.That(cut.FindAll("[aria-invalid=true], [role=alert], [aria-describedby]"), Is.Empty);
        Assert.That(zone.Level, Is.EqualTo(5.00m));
        Assert.That(await cut.InvokeAsync(() => cut.Instance.ValidateBounds()), Is.True);
    }

    [Test]
    public void EditBound_UnnamedResistanceZone_KeepsEqualBoundErrorWithZoneAfterRemoval()
    {
        using BunitContext ctx = new();
        DefinitionEditModel model = DefinitionEditModel.Empty();
        model.AddResistanceZone();
        model.AddResistanceZone();
        ZoneEditModel zone = model.ResistanceZones[1];
        zone.Lower = 7m;
        zone.Level = 8m;
        zone.Upper = 9m;
        IRenderedComponent<DefinitionEditor> cut = ctx.Render<DefinitionEditor>(
            parameters => parameters.Add(component => component.Model, model));
        string lowerId = zone.FieldId(nameof(zone.Lower));

        cut.Find($"#{lowerId}").Input("8");
        Assert.That(cut.Find(".te-zone-errors p").TextContent,
            Is.EqualTo("Resistance zone 2: Lower (8) must be less than Level (8)."));
        cut.FindAll("button").Single(button => button.TextContent.Contains("Add resistance")).Click();
        cut.FindAll("button").First(button => button.TextContent == "Remove zone").Click();

        Assert.That(cut.Find(".te-zone-errors p").TextContent,
            Is.EqualTo("Resistance zone 1: Lower (8) must be less than Level (8)."));
        Assert.That(cut.Find($"#{lowerId}").GetAttribute("aria-invalid"), Is.EqualTo("true"));
        Assert.That(cut.FindAll("input[aria-invalid=true]"), Has.Count.EqualTo(2));
        Assert.That(cut.FindAll("[role=alert]"), Is.Empty);
    }

    [Test]
    public void ChangeResistanceEntry_DefaultOff_OptsInAndOutWithoutChangingBreakout()
    {
        using BunitContext ctx = new();
        DefinitionEditModel model = DefinitionEditModel.Empty();
        model.AddResistanceZone();
        model.ResistanceZones[0].Conditions[0].ActionId = "existing-action";
        int changes = 0;
        IRenderedComponent<DefinitionEditor> cut = ctx.Render<DefinitionEditor>(parameters => parameters
            .Add(component => component.Model, model)
            .Add(component => component.OnChanged, () => changes++));
        Assert.That(cut.Find("input[type=checkbox]").HasAttribute("checked"), Is.False);

        cut.Find("input[type=checkbox]").Change(true);

        Assert.That(model.ResistanceZones[0].ToDto().Conditions!.Select(condition => condition.Type),
            Is.EqualTo(new[] { "breakout", "resistance-entry" }));
        Assert.That(cut.Find("input[aria-label='resistance-entry action identifier']").GetAttribute("value"),
            Is.EqualTo("publish-signal"));
        Assert.That(cut.Markup, Does.Contain("sampled jump above the whole band"));
        cut.Find("input[type=checkbox]").Change(false);

        Assert.That(changes, Is.EqualTo(2));
        Assert.That(model.ResistanceZones[0].Conditions.Single().ActionId, Is.EqualTo("existing-action"));
        Assert.That(cut.FindAll("input[aria-label='resistance-entry action identifier']"), Is.Empty);
    }

    [Test]
    public void RemoveZone_OnlySupportZone_RemovesItAndInvokesOnChanged()
    {
        using BunitContext ctx = new();
        DefinitionEditModel model = DefinitionEditModel.Empty();
        model.AddSupportZone();
        int changes = 0;
        IRenderedComponent<DefinitionEditor> cut = ctx.Render<DefinitionEditor>(
            parameters => parameters
                .Add(component => component.Model, model)
                .Add(component => component.OnChanged, () => changes++));

        IElement remove = cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Remove zone"));
        remove.Click();

        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(model.SupportZones, Is.Empty);
        });
    }

    [Test]
    public void RemoveZone_OnlyResistanceZone_RemovesItAndInvokesOnChanged()
    {
        using BunitContext ctx = new();
        DefinitionEditModel model = DefinitionEditModel.Empty();
        model.AddResistanceZone();
        int changes = 0;
        IRenderedComponent<DefinitionEditor> cut = ctx.Render<DefinitionEditor>(
            parameters => parameters
                .Add(component => component.Model, model)
                .Add(component => component.OnChanged, () => changes++));

        IElement remove = cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Remove zone"));
        remove.Click();

        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(model.ResistanceZones, Is.Empty);
        });
    }

    [Test]
    public void AddSupportZone_EmptyModel_AddsZoneAndInvokesOnChanged()
    {
        using BunitContext ctx = new();
        DefinitionEditModel model = DefinitionEditModel.Empty();
        int changes = 0;
        IRenderedComponent<DefinitionEditor> cut = ctx.Render<DefinitionEditor>(
            parameters => parameters
                .Add(component => component.Model, model)
                .Add(component => component.OnChanged, () => changes++));

        IElement add = cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Add support"));
        add.Click();

        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(1));
            Assert.That(model.SupportZones, Has.Count.EqualTo(1));
        });
    }
}
