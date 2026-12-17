using System.Diagnostics;
using System.Reflection;

namespace Vault.Core.Tests;

/// <summary>
/// Swift's <c>String(describing:)</c>, <c>String(reflecting:)</c> and <c>Mirror(reflecting:)</c> for the redacted
/// credential types. On Windows they are <c>ToString()</c>, <c>[DebuggerDisplay]</c> and <c>[DebuggerTypeProxy]</c>.
/// </summary>
internal static class NetglueRedaction
{
    /// <summary><c>String(reflecting:)</c>: what the debugger shows for the value.</summary>
    internal static string Reflecting(object value) =>
        value.GetType().GetCustomAttribute<DebuggerDisplayAttribute>()?.Value ?? value.ToString()!;

    /// <summary><c>Mirror(reflecting:).children.isEmpty</c>: the debugger view of the value has no members to show.</summary>
    internal static bool MirrorIsEmpty(object value)
    {
        var proxy = value.GetType().GetCustomAttribute<DebuggerTypeProxyAttribute>();
        if (proxy?.ProxyTypeName is not { } name || (Type.GetType(name) ?? value.GetType().Assembly.GetType(name.Split(',')[0])) is not { } view) return false;
        return view.GetProperties(BindingFlags.Public | BindingFlags.Instance).Length == 0
            && view.GetFields(BindingFlags.Public | BindingFlags.Instance).Length == 0;
    }
}
