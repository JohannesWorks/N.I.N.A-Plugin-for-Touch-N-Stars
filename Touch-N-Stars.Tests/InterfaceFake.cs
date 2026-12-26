using System;
using System.Reflection;
using System.Threading.Tasks;

namespace TouchNStars.Tests;

/// <summary>Interface fake without a mocking library: every call goes to a handler.</summary>
public class InterfaceFake : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

    /// <summary>For mediators: named as in NINA, where the plugin finds the view model of a device by reflection.</summary>
    protected object? handler;

    public static void SetViewModel(object mediator, object? viewModel) => ((InterfaceFake)mediator).handler = viewModel;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        object? result = Handler?.Invoke(targetMethod!, args);
        return result ?? DefaultFor(targetMethod!.ReturnType);
    }

    public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, InterfaceFake>();
        ((InterfaceFake)(object)proxy).Handler = handler;
        return proxy;
    }

    private static object? DefaultFor(Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type == typeof(Task<bool>)) return Task.FromResult(true);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            Type inner = type.GetGenericArguments()[0];
            MethodInfo fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
            return fromResult.Invoke(null, new[] { inner.IsValueType ? Activator.CreateInstance(inner) : null });
        }
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
