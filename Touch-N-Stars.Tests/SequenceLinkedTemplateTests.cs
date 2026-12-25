using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.Utility;
using NINA.ViewModel.Sequencer;
using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>NINA's editor rules for linked templates, and its unsaved-changes mark after a move.</summary>
[Collection(MediatorsCollection.Name)]
public class SequenceLinkedTemplateTests
{
    private static TemplateReference Reference() => new()
    {
        SourceKind = TemplateReferenceSourceKind.User,
        RelativePath = "Night.template.json",
        DisplayName = "Night"
    };

    private static TemplateLinkResolver Library(string itemName)
    {
        var resolver = new TemplateLinkResolver();
        Load(resolver, itemName);
        return resolver;
    }

    private static void Load(TemplateLinkResolver resolver, string itemName)
    {
        var content = new SequentialContainer { Name = "Night" };
        content.Add(new Annotation { Name = itemName });
        var settings = InterfaceFake.Create<ISequenceSettings>((_, _) => null);
        var active = InterfaceFake.Create<IProfile>((m, _) => m.Name == "get_SequenceSettings" ? settings : null);
        var profile = InterfaceFake.Create<IProfileService>((m, _) => m.Name == "get_ActiveProfile" ? active : null);
        resolver.UpdateTemplates(
            [new TemplatedSequenceContainer(profile, "LblTemplate_UserTemplates", content, Reference(), null)], true, null);
    }

    [Fact]
    public void ALinkedTemplateAndItsContentTakeNoInstructions()
    {
        var link = new LinkedTemplateContainer(Library("Item")) { TemplateReference = Reference() };
        Assert.True(link.TryResolveTemplate());
        var content = Assert.IsAssignableFrom<ISequenceContainer>(Assert.Single(link.Items));

        Assert.NotNull(SequenceController.ItemPlacementProblem(link));
        Assert.NotNull(SequenceController.ItemPlacementProblem(content));
        Assert.NotNull(SequenceController.LinkedTemplateTriggersAndConditionsProblem(link));

        var plain = new SequentialContainer();
        Assert.Null(SequenceController.ItemPlacementProblem(plain));
        Assert.Null(SequenceController.LinkedTemplateTriggersAndConditionsProblem(plain));
    }

    [Fact]
    public void ALoadedSequenceTakesLinkedTemplatesFromTheLibrary()
    {
        var resolver = Library("Old");
        var filled = new LinkedTemplateContainer(resolver) { TemplateReference = Reference() };
        Assert.True(filled.TryResolveTemplate());
        Load(resolver, "New");
        var collapsed = new LinkedTemplateContainer(resolver) { TemplateReference = Reference() };
        var root = new SequentialContainer();
        root.Add(filled);
        root.Add(collapsed);

        SequenceController.ResolveLinkedTemplates(root, 0);

        var content = Assert.IsAssignableFrom<ISequenceContainer>(Assert.Single(filled.Items));
        Assert.Equal("New", Assert.Single(content.Items).Name);
        Assert.Equal(TemplateLinkState.Resolved, collapsed.LinkState);
        Assert.Empty(collapsed.Items);
    }

    [Fact]
    public void ALinkedTemplateWithOpenEditsStaysAsItIs()
    {
        var resolver = Library("Old");
        var link = new LinkedTemplateContainer(resolver) { TemplateReference = Reference() };
        Assert.True(link.TryResolveTemplate());
        var root = new SequentialContainer();
        root.Add(link);
        link.BeginEditTemplateCommand.Execute(null);
        Assert.True(link.HasOpenEdits);
        // Its content holds another linked template that has to be left alone as well
        var nested = new LinkedTemplateContainer(resolver) { TemplateReference = Reference() };
        ((ISequenceContainer)link.Items[0]).Add(nested);
        var state = nested.LinkState;
        Assert.NotEqual(TemplateLinkState.Resolved, state);

        SequenceController.ResolveLinkedTemplates(root, 0);

        Assert.Equal(state, nested.LinkState);
        Assert.Equal("Old", ((ISequenceContainer)link.Items[0]).Items[0].Name);
    }

    [Fact]
    public void AMoveMarksTheSequenceAsChanged()
    {
        var root = new SequenceRootContainer();
        var sequencer = InterfaceFake.Create<ISequencer>((m, _) => m.Name == "get_MainContainer" ? root : null);
        var sequence2 = InterfaceFake.Create<ISequence2VM>((m, _) => m.Name == "get_Sequencer" ? sequencer : null);
        var navigation = InterfaceFake.Create<ISequenceNavigationVM>((m, _) => m.Name switch
        {
            "get_Initialized" => true,
            "get_Sequence2VM" => sequence2,
            _ => null
        });
        var mediator = new SequenceMediator();
        mediator.RegisterSequenceNavigation(navigation);
        using var mediators = new MediatorsScope(mediator);
        ISequenceItem first = new Annotation(), second = new Annotation();
        var list = new List<ISequenceItem> { first, second };
        root.ClearHasChanged();

        SequenceController.ReorderWithinList(list, first, 0);
        Assert.False(root.DoesHaveChanges("*"));

        SequenceController.ReorderWithinList(list, first, 2);
        Assert.Equal([second, first], list);
        Assert.True(root.DoesHaveChanges("*"));
    }
}
