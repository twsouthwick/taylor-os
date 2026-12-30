using System.Reflection;
using System.Reflection.Emit;

namespace TayOs.Panes.Tests;

public sealed record PaneDependency(Type Target, string Via);

public sealed record PaneLiteral(string Value, string Via);

public sealed record PaneBoundaryViolation(string SourcePane, string Source, string TargetPane, string Target, string Via)
{
    public override string ToString() => $"{SourcePane}: {Source} -> {TargetPane}: {Target} (via {Via})";
}

// Finds references from one listed concrete pane namespace (<root>.<Pane>) to another listed pane. Everything else,
// including the root namespace and shared sub-namespaces such as <root>.Layout, is shared. References are read from
// signatures, attributes (including Type[] arguments), locals, catch clauses and resolved IL
// tokens, so uses inside method bodies, lambdas, iterators and generated Razor render code are included.
public static class PaneNamespaceBoundary
{
    private const BindingFlags Declared =
        BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private const string RazorGeneratedPrefix = "__Blazor.";

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => code.Value);

    public static IReadOnlyList<PaneBoundaryViolation> FindViolations(IEnumerable<Assembly> assemblies, string root,
        IReadOnlySet<string> panes)
    {
        var violations = new HashSet<PaneBoundaryViolation>();
        foreach (var type in assemblies.Distinct().SelectMany(assembly => assembly.GetTypes()))
        {
            if (PaneOf(type, root, panes) is not { } sourcePane)
                continue;
            foreach (var dependency in DependenciesOf(type))
            {
                if (PaneOf(dependency.Target, root, panes) is { } targetPane && targetPane != sourcePane)
                {
                    violations.Add(new(sourcePane, Describe(Outermost(type)), targetPane,
                        Describe(dependency.Target), dependency.Via));
                }
            }
        }

        return violations.OrderBy(violation => violation.ToString(), StringComparer.Ordinal).ToArray();
    }

    // The listed pane that owns a type, or null for shared types. Nested and compiler-generated types belong to their
    // outermost declaring type, and Razor's __Blazor.<namespace> helpers belong to the component's namespace.
    public static string? PaneOf(Type type, string root, IReadOnlySet<string> panes)
    {
        var ns = Outermost(type).Namespace ?? "";
        if (ns.StartsWith(RazorGeneratedPrefix, StringComparison.Ordinal))
            ns = ns[RazorGeneratedPrefix.Length..];
        if (!ns.StartsWith(root + ".", StringComparison.Ordinal))
            return null;
        var rest = ns[(root.Length + 1)..];
        var dot = rest.IndexOf('.');
        var pane = dot < 0 ? rest : rest[..dot];
        return panes.Contains(pane) ? pane : null;
    }

    public static IEnumerable<PaneDependency> DependenciesOf(Type type)
    {
        var found = new List<PaneDependency>();
        var name = Describe(type);
        void Add(Type? target, string via)
        {
            foreach (var expanded in Expand(target))
                found.Add(new(expanded, via));
        }
        void AddAttributes(IEnumerable<CustomAttributeData> attributes, string via)
        {
            foreach (var attribute in attributes)
            {
                Add(attribute.AttributeType, via);
                foreach (var argument in attribute.ConstructorArguments.Concat(attribute.NamedArguments.Select(n => n.TypedValue)))
                    AddArgument(argument, via);
            }
        }
        void AddArgument(CustomAttributeTypedArgument argument, string via)
        {
            Add(argument.ArgumentType, via);
            if (argument.Value is Type value)
                Add(value, via);
            else if (argument.Value is IEnumerable<CustomAttributeTypedArgument> elements)
            {
                foreach (var element in elements)
                    AddArgument(element, via);
            }
        }

        Add(type.BaseType, $"{name} base type");
        foreach (var contract in type.GetInterfaces())
            Add(contract, $"{name} interface");
        AddAttributes(type.CustomAttributes, $"{name} attribute");
        if (type.IsGenericTypeDefinition)
        {
            foreach (var constraint in type.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()))
                Add(constraint, $"{name} generic constraint");
        }

        foreach (var field in type.GetFields(Declared))
        {
            Add(field.FieldType, $"{name}.{field.Name}");
            AddAttributes(field.CustomAttributes, $"{name}.{field.Name}");
        }

        foreach (var property in type.GetProperties(Declared))
        {
            Add(property.PropertyType, $"{name}.{property.Name}");
            AddAttributes(property.CustomAttributes, $"{name}.{property.Name}");
        }

        foreach (var evt in type.GetEvents(Declared))
        {
            Add(evt.EventHandlerType, $"{name}.{evt.Name}");
            AddAttributes(evt.CustomAttributes, $"{name}.{evt.Name}");
        }

        foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            var via = $"{name}.{method.Name}";
            AddAttributes(method.CustomAttributes, via);
            if (method is MethodInfo info)
            {
                Add(info.ReturnType, via);
                AddAttributes(info.ReturnParameter.CustomAttributes, via);
            }

            foreach (var parameter in method.GetParameters())
            {
                Add(parameter.ParameterType, via);
                AddAttributes(parameter.CustomAttributes, via);
            }

            if (method.IsGenericMethodDefinition)
            {
                foreach (var constraint in method.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()))
                    Add(constraint, via);
            }

            if (method.GetMethodBody() is not { } body)
                continue;
            foreach (var local in body.LocalVariables)
                Add(local.LocalType, $"{via} local");
            foreach (var clause in body.ExceptionHandlingClauses)
            {
                if (clause.Flags == ExceptionHandlingClauseOptions.Clause)
                    Add(clause.CatchType, $"{via} catch");
            }

            foreach (var member in BodyOperands(method, body).OfType<MemberInfo>())
            {
                switch (member)
                {
                    case Type target:
                        Add(target, $"{via} body");
                        break;
                    case FieldInfo field:
                        Add(field.DeclaringType, $"{via} body");
                        Add(field.FieldType, $"{via} body");
                        break;
                    case MethodBase called:
                        Add(called.DeclaringType, $"{via} body");
                        if (called is MethodInfo calledInfo)
                        {
                            Add(calledInfo.ReturnType, $"{via} body");
                            if (calledInfo.IsGenericMethod)
                            {
                                foreach (var argument in calledInfo.GetGenericArguments())
                                    Add(argument, $"{via} body");
                            }
                        }

                        foreach (var parameter in called.GetParameters())
                            Add(parameter.ParameterType, $"{via} body");
                        break;
                }
            }
        }

        return found;
    }

    private static IEnumerable<Type> Expand(Type? type)
    {
        if (type is null || type.IsGenericParameter)
            yield break;
        if (type.HasElementType)
        {
            foreach (var element in Expand(type.GetElementType()))
                yield return element;
            yield break;
        }

        if (type.IsFunctionPointer)
        {
            foreach (var part in type.GetFunctionPointerParameterTypes().Append(type.GetFunctionPointerReturnType()))
            {
                foreach (var expanded in Expand(part))
                    yield return expanded;
            }

            yield break;
        }

        if (type.IsConstructedGenericType)
        {
            yield return type.GetGenericTypeDefinition();
            foreach (var argument in type.GetGenericArguments())
            {
                foreach (var expanded in Expand(argument))
                    yield return expanded;
            }

            yield break;
        }

        yield return type;
    }

    public static string? ReadStringConstant(FieldInfo field)
    {
        if (!field.IsLiteral || field.FieldType != typeof(string))
            return null;

        try
        {
            return (string?)field.GetRawConstantValue();
        }
        catch (NotSupportedException)
        {
            // Coverage instrumentation can leave a literal field without a readable constant value.
            return null;
        }
    }

    // String constants a type declares or loads: const field values, attribute arguments and ldstr operands in
    // its own method bodies. Nested and compiler-generated types report their own literals.
    public static IEnumerable<PaneLiteral> StringLiteralsOf(Type type)
    {
        var name = Describe(type);
        IEnumerable<PaneLiteral> FromAttributes(IEnumerable<CustomAttributeData> attributes, string via) => attributes
            .SelectMany(attribute => attribute.ConstructorArguments.Concat(attribute.NamedArguments.Select(n => n.TypedValue)))
            .SelectMany(argument => argument.Value is IEnumerable<CustomAttributeTypedArgument> elements ? elements : [argument])
            .Select(argument => argument.Value).OfType<string>().Select(value => new PaneLiteral(value, via));

        foreach (var literal in FromAttributes(type.CustomAttributes, $"{name} attribute"))
            yield return literal;
        foreach (var field in type.GetFields(Declared))
        {
            if (ReadStringConstant(field) is { } value)
                yield return new(value, $"{name}.{field.Name}");
            foreach (var literal in FromAttributes(field.CustomAttributes, $"{name}.{field.Name}"))
                yield return literal;
        }

        foreach (var member in type.GetProperties(Declared).Cast<MemberInfo>().Concat(type.GetEvents(Declared)))
        {
            foreach (var literal in FromAttributes(member.CustomAttributes, $"{name}.{member.Name}"))
                yield return literal;
        }

        foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
        {
            var via = $"{name}.{method.Name}";
            foreach (var literal in FromAttributes(method.CustomAttributes, via)
                .Concat(method.GetParameters().SelectMany(parameter => FromAttributes(parameter.CustomAttributes, via))))
            {
                yield return literal;
            }

            if (method.GetMethodBody() is not { } body)
                continue;
            foreach (var value in BodyOperands(method, body).OfType<string>())
                yield return new(value, $"{via} body");
        }
    }

    // Resolved member tokens and ldstr strings in a method body, in IL order.
    private static IEnumerable<object> BodyOperands(MethodBase method, MethodBody body)
    {
        var il = body.GetILAsByteArray() ?? [];
        var module = method.Module;
        var typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var position = 0;
        while (position < il.Length)
        {
            short value = il[position++];
            if (value == 0xFE)
                value = unchecked((short)(0xFE00 | il[position++]));
            if (!OpCodesByValue.TryGetValue(value, out var opCode))
                throw new InvalidOperationException($"Unknown IL opcode 0x{value:X} in {Describe(method.DeclaringType!)}.{method.Name}.");

            switch (opCode.OperandType)
            {
                case OperandType.InlineType:
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineTok:
                    var token = BitConverter.ToInt32(il, position);
                    yield return module.ResolveMember(token, typeArguments, methodArguments)
                        ?? throw new InvalidOperationException($"Could not resolve token 0x{token:X8}.");
                    position += 4;
                    break;
                case OperandType.InlineString:
                    yield return module.ResolveString(BitConverter.ToInt32(il, position));
                    position += 4;
                    break;
                case OperandType.InlineSwitch:
                    position += 4 + (4 * BitConverter.ToInt32(il, position));
                    break;
                case OperandType.InlineNone:
                    break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;
                case OperandType.InlineVar:
                    position += 2;
                    break;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;
                default:
                    position += 4;
                    break;
            }
        }
    }

    private static Type Outermost(Type type)
    {
        while (!type.IsGenericParameter && type.DeclaringType is { } outer)
            type = outer;
        return type;
    }

    private static string Describe(Type type) => type.FullName ?? type.Name;
}
