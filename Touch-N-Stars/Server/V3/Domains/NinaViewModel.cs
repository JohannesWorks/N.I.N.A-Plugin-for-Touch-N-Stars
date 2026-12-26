using System;
using System.Reflection;
using System.Windows.Input;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.ViewModel.Sequencer;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// The view model behind a mediator. NINA hands neither its list of devices nor "cancel connecting" and "halt" to plugins;
/// they are public, but only in the view model, and nothing leads there except this one private field. The ninaAPI goes the
/// same way. Only for what the mediator cannot do itself.
/// </summary>
internal static class NinaViewModel
{
    /// <summary>In <c>DeviceMediator</c>, the base class of all of them.</summary>
    private const string Field = "handler";

    public static object Of(object mediator)
    {
        FieldInfo field = mediator.GetType().GetField(Field, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{mediator.GetType().Name} has no view model in this version of NINA");
        return field.GetValue(mediator) ?? throw new InvalidOperationException("NINA is not ready yet");
    }

    public static T Property<T>(object mediator, string name) where T : class
    {
        object viewModel = Of(mediator);
        return viewModel.GetType().GetProperty(name)?.GetValue(viewModel) as T
            ?? throw new InvalidOperationException($"{viewModel.GetType().Name} has no {name} in this version of NINA");
    }

    public static T Value<T>(object mediator, string name) where T : struct
    {
        object viewModel = Of(mediator);
        return viewModel.GetType().GetProperty(name)?.GetValue(viewModel) is T value
            ? value
            : throw new InvalidOperationException($"{viewModel.GetType().Name} has no {name} in this version of NINA");
    }

    public static void Execute(object mediator, string command, object parameter = null) =>
        Property<ICommand>(mediator, command).Execute(parameter);

    /// <summary>Whether what this button has started is still running: until then NINA does not let it be pressed again.</summary>
    public static bool IsRunning(object mediator, string command)
    {
        try
        {
            return !Property<ICommand>(mediator, command).CanExecute(null);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static bool IsAnySequenceRunning(ISequenceMediator mediator) =>
        mediator?.IsAdvancedSequenceRunning() == true || IsSimpleSequenceRunning(mediator);

    /// <summary>The mediator only tells it of the advanced one.</summary>
    public static bool IsSimpleSequenceRunning(ISequenceMediator mediator)
    {
        object navigation = mediator?.GetType().GetField("sequenceNavigation", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(mediator);
        object simple = (navigation as ISequenceNavigationVM)?.SimpleSequenceVM;
        return simple?.GetType().GetProperty("IsRunning")?.GetValue(simple) is true;
    }
}
