using MoDi.App.Contracts.Plugins;

namespace MoDi.Runtime;

/// <summary>Admits only shapes the scope wrappers can actually retain; not a malicious-code sandbox.</summary>
internal static class ServiceContractShape
{
    internal static bool IsManagementControl(Type type) => type == typeof(IPluginImportCommands) || type == typeof(MoDi.App.Contracts.IPluginCatalogService);
    internal static void Validate(Type contract)
    {
        foreach (var method in new[] { contract }.Concat(contract.GetInterfaces()).SelectMany(type => type.GetMethods()))
        {
            if (HasAuthority(method.ReturnType, []) || method.GetParameters().Any(parameter => HasAuthority(parameter.ParameterType, [])))
                throw new ServiceAccessException(PluginFailureCode.Unauthorized);
            if (UnsupportedResult(method.ReturnType, false) ||
                (IsAsync(method.ReturnType) && method.GetParameters().Any(parameter => parameter.ParameterType.IsByRef || parameter.ParameterType.IsByRefLike)))
                throw new ServiceAccessException(PluginFailureCode.Incompatible);
        }
    }
    private static bool HasAuthority(Type type, HashSet<Type> seen)
    {
        if (!seen.Add(type)) return false;
        if (new[] { type }.Concat(type.GetInterfaces()).Any(item => IsManagementControl(item) || (item.IsInterface && item.Namespace == "MoDi.App.Contracts.Transports") ||
            item == typeof(IServicePublisher) || item == typeof(IServiceResolver) || item == typeof(IResourceScope) ||
            item == typeof(IServiceConsumerContext) || item == typeof(IPluginContext) || item == typeof(IBusinessContext))) return true;
        return type.GenericTypeArguments.Any(item => HasAuthority(item, seen)) ||
            (type.HasElementType && HasAuthority(type.GetElementType()!, seen));
    }
    private static bool IsAsync(Type type) => typeof(Task).IsAssignableFrom(type) || type == typeof(ValueTask) ||
        (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(ValueTask<>) || type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))) ||
        type.GetInterfaces().Any(item => item.IsGenericType && item.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));
    private static bool UnsupportedResult(Type type, bool nested)
    {
        if (IsAsync(type))
        {
            if (nested) return true;
            if (type == typeof(Task) || type == typeof(ValueTask)) return false;
            if (!type.IsGenericType || (type.GetGenericTypeDefinition() != typeof(Task<>) &&
                type.GetGenericTypeDefinition() != typeof(ValueTask<>) && type.GetGenericTypeDefinition() != typeof(IAsyncEnumerable<>))) return true;
        }
        return type.GenericTypeArguments.Any(item => UnsupportedResult(item, true)) ||
            (type.HasElementType && UnsupportedResult(type.GetElementType()!, true));
    }
}
