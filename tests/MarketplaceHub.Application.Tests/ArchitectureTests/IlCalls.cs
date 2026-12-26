using System.Reflection;
using System.Reflection.Emit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// The calls in a compiled assembly (methods, setters and constructors), for a guard that no spelling in the source may hide from.
internal static class IlCalls
{
    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(opCode => opCode.Value);

    internal static IEnumerable<(MethodBase Caller, MethodBase Called)> Of(Assembly assembly)
    {
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException exception) { types = [.. exception.Types.OfType<Type>()]; }
        foreach (var type in types)
            foreach (var method in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OfType<MethodBase>())
            {
                byte[]? il;
                try { il = method.GetMethodBody()?.GetILAsByteArray(); }
                catch (Exception) { continue; }
                if (il is null) continue;
                foreach (var token in MethodTokens(il))
                {
                    MethodBase? called;
                    try
                    {
                        called = method.Module.ResolveMethod(token, type.IsGenericType ? type.GetGenericArguments() : null, method.IsGenericMethod ? method.GetGenericArguments() : null);
                    }
                    catch (Exception) { continue; }
                    if (called is not null) yield return (method, called);
                }
            }
    }

    // The outermost type a compiled method belongs to (a state machine or a lambda is a nested type of it).
    internal static Type Outer(MethodBase method)
    {
        var type = method.DeclaringType!;
        while (type.DeclaringType is not null) type = type.DeclaringType;
        return type;
    }

    // `Type.Method` of the code a compiled method came from: the outer type, and the method a state machine or a lambda belongs to.
    internal static string Where(MethodBase method)
    {
        var inner = method.DeclaringType!;
        var name = method.Name;
        if (name.StartsWith('<')) name = name[1..name.IndexOf('>', StringComparison.Ordinal)];
        else if (inner.Name.StartsWith('<')) name = inner.Name[1..inner.Name.IndexOf('>', StringComparison.Ordinal)];
        return $"{Outer(method).Name}.{name}";
    }

    private static IEnumerable<int> MethodTokens(byte[] il)
    {
        var i = 0;
        while (i < il.Length)
        {
            OpCode op;
            if (il[i] == 0xFE) { op = OpCodesByValue[(short)(0xFE00 | il[i + 1])]; i += 2; }
            else { op = OpCodesByValue[il[i]]; i++; }
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                case OperandType.InlineMethod: yield return BitConverter.ToInt32(il, i); i += 4; break;
                default: i += 4; break;
            }
        }
    }
}
