// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using EricksonLopez.Idempotency;
using EricksonLopez.Idempotency.AspNetCore;
using EricksonLopez.Idempotency.MariaDb;
using EricksonLopez.Idempotency.Mediator;
using EricksonLopez.Idempotency.MySql;
using EricksonLopez.Idempotency.Oracle;
using EricksonLopez.Idempotency.PostgreSql;
using EricksonLopez.Idempotency.Redis;
using EricksonLopez.Idempotency.Result;
using EricksonLopez.Idempotency.SqlServer;
using EricksonLopez.Idempotency.Sqlite;
using EricksonLopez.Idempotency.Testing;
using Xunit;

namespace EricksonLopez.Idempotency.ArchitectureTests;

/// <summary>
/// Architectural rules verifying Clean Architecture boundaries, dependency directions, and isolation across the ecosystem.
/// </summary>
public sealed class CleanArchitectureTests
{
    private const BindingFlags DeclaredMemberFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Type[] StorageStoreTypes =
    [
        typeof(SqlServerIdempotencyStore),
        typeof(PostgreSqlIdempotencyStore),
        typeof(MySqlIdempotencyStore),
        typeof(MariaDbIdempotencyStore),
        typeof(OracleIdempotencyStore),
        typeof(SqliteIdempotencyStore),
        typeof(RedisIdempotencyStore),
        typeof(InMemoryIdempotencyStore)
    ];

    private static readonly string[] StorageAssemblyNames = StorageStoreTypes
        .Select(t => t.Assembly.GetName().Name!)
        .ToArray();

    [Fact]
    public void Abstractions_MustNot_DependOn_InfrastructureOrWebFrameworks()
    {
        var violations = FindDependencyViolations(
            typeof(IIdempotencyStore).Assembly,
            "Npgsql",
            "Dapper",
            "Microsoft.AspNetCore",
            "Microsoft.AspNetCore.Http",
            "Microsoft.AspNetCore.Mvc",
            "Microsoft.Data.SqlClient",
            "MySqlConnector",
            "Oracle.ManagedDataAccess",
            "Microsoft.Data.Sqlite",
            "StackExchange.Redis");

        violations.Should().BeEmpty(
            because: "EricksonLopez.Idempotency.Abstractions must remain purely contract-based with zero infrastructure or presentation dependencies.");
    }

    [Fact]
    public void CoreEngine_MustNot_DependOn_DatabaseOrAspNetCoreAdapters()
    {
        var violations = FindDependencyViolations(
            typeof(IdempotencyEngine).Assembly,
            "Npgsql",
            "Dapper",
            "Microsoft.AspNetCore.Http",
            "Microsoft.AspNetCore.Mvc",
            "EricksonLopez.Idempotency.PostgreSql",
            "EricksonLopez.Idempotency.SqlServer",
            "EricksonLopez.Idempotency.MySql",
            "EricksonLopez.Idempotency.MariaDb",
            "EricksonLopez.Idempotency.Oracle",
            "EricksonLopez.Idempotency.Sqlite",
            "EricksonLopez.Idempotency.Redis",
            "EricksonLopez.Idempotency.AspNetCore");

        violations.Should().BeEmpty(
            because: "The core Idempotency engine must be completely decoupled from concrete persistence and web adapters.");
    }

    [Fact]
    public void AllStorageProviders_MustNot_DependOn_CoreEngine()
    {
        var coreEngineAssembly = typeof(IdempotencyEngine).Assembly;
        var coreEngineTypeNames = coreEngineAssembly.GetExportedTypes()
            .Where(t => t.FullName is not null)
            .Select(t => t.FullName!)
            .ToHashSet(StringComparer.Ordinal);

        var assemblies = StorageStoreTypes
            .Select(t => t.Assembly)
            .Append(typeof(IdempotencyErrors).Assembly);

        foreach (var asm in assemblies)
        {
            var referenced = asm.GetReferencedAssemblies();
            referenced.Should().NotContain(
                r => r.Name == "EricksonLopez.Idempotency",
                because: $"Assembly '{asm.GetName().Name}' must only depend on Abstractions, not on Core Engine.");

            var violations = FindAssemblyTypeViolations(asm, coreEngineAssembly, coreEngineTypeNames);
            violations.Should().BeEmpty(
                because: $"Types in '{asm.GetName().Name}' must not reference Core Engine types.");
        }
    }

    [Fact]
    public void AllStorageProviders_MustNot_DependOn_Dapper()
    {
        foreach (var storeType in StorageStoreTypes)
        {
            var asm = storeType.Assembly;
            var referenced = asm.GetReferencedAssemblies();
            referenced.Should().NotContain(
                r => r.Name != null && r.Name.StartsWith("Dapper", StringComparison.OrdinalIgnoreCase),
                because: $"Storage provider '{asm.GetName().Name}' must use pure ADO.NET and never reference Dapper.");

            var violations = FindDependencyViolations(asm, "Dapper");
            violations.Should().BeEmpty(
                because: $"Types in '{asm.GetName().Name}' must not have any dependency on Dapper.");
        }
    }

    [Fact]
    public void StorageProviders_MustNot_CrossReference_SiblingStorageProviders()
    {
        foreach (var storeType in StorageStoreTypes)
        {
            var asm = storeType.Assembly;
            var currentName = asm.GetName().Name!;
            var siblingNames = StorageAssemblyNames
                .Where(name => !string.Equals(name, currentName, StringComparison.Ordinal))
                .ToArray();

            var referenced = asm.GetReferencedAssemblies().Select(r => r.Name).ToArray();
            foreach (var sibling in siblingNames)
            {
                referenced.Should().NotContain(
                    sibling,
                    because: $"Storage provider '{currentName}' must be isolated and not reference sibling provider '{sibling}'.");
            }

            var violations = FindDependencyViolations(asm, siblingNames);
            violations.Should().BeEmpty(
                because: $"Storage provider '{currentName}' types must not depend on sibling storage provider types.");
        }
    }

    [Fact]
    public void PresentationAdapters_MustNot_DependOn_ConcretePersistenceProviders()
    {
        var presentationAssemblies = new[]
        {
            typeof(IdempotencyMiddleware).Assembly,
            typeof(IdempotencyPipelineBehavior<,>).Assembly
        };

        foreach (var presAsm in presentationAssemblies)
        {
            var referenced = presAsm.GetReferencedAssemblies().Select(r => r.Name).ToArray();
            foreach (var storageName in StorageAssemblyNames)
            {
                referenced.Should().NotContain(
                    storageName,
                    because: $"Presentation adapter '{presAsm.GetName().Name}' must not reference persistence provider '{storageName}'.");
            }

            var violations = FindDependencyViolations(presAsm, StorageAssemblyNames);
            violations.Should().BeEmpty(
                because: $"Presentation adapter '{presAsm.GetName().Name}' must only depend on Abstractions/Core and never on concrete database implementations.");
        }
    }

    [Theory]
    [InlineData(typeof(IdempotencyKey))]
    [InlineData(typeof(IdempotencyScope))]
    [InlineData(typeof(IdempotencyContext))]
    [InlineData(typeof(CachedIdempotencyResponse))]
    [InlineData(typeof(IdempotencyClaimResult))]
    [InlineData(typeof(ExecutionResponse))]
    [InlineData(typeof(IdempotencyPipelineResult))]
    public void AbstractionsValueObjectsAndContextRecords_MustBe_Immutable(Type type)
    {
        // 1. All instance fields must be init-only (readonly)
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        foreach (var field in fields)
        {
            field.IsInitOnly.Should().BeTrue(
                because: $"Field '{field.Name}' in '{type.Name}' must be readonly to preserve immutability.");
        }

        // 2. All public properties must not have mutating setters (only get-only or init-only)
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var prop in properties)
        {
            if (prop.CanWrite)
            {
                var setMethod = prop.SetMethod;
                setMethod.Should().NotBeNull();
                var isInitOnly = setMethod!.ReturnParameter.GetRequiredCustomModifiers()
                    .Contains(typeof(System.Runtime.CompilerServices.IsExternalInit));

                isInitOnly.Should().BeTrue(
                    because: $"Property '{prop.Name}' in '{type.Name}' must be init-only or get-only.");
            }
        }
    }

    private static IReadOnlyList<string> FindDependencyViolations(Assembly assembly, params string[] forbiddenPrefixes)
    {
        var violations = new HashSet<string>(StringComparer.Ordinal);

        foreach (var referencedAssembly in assembly.GetReferencedAssemblies())
        {
            if (referencedAssembly.Name is not { } referencedName)
            {
                continue;
            }

            foreach (var prefix in forbiddenPrefixes)
            {
                if (MatchesSegmentPrefix(referencedName, prefix))
                {
                    violations.Add($"Assembly '{assembly.GetName().Name}' references forbidden assembly '{referencedName}' (rule: '{prefix}').");
                }
            }
        }

        foreach (var definedType in GetDefinedTypesSafely(assembly))
        {
            foreach (var dependencyType in CollectReferencedTypes(definedType))
            {
                if (dependencyType.Assembly == assembly)
                {
                    continue;
                }

                var depAssemblyName = dependencyType.Assembly.GetName().Name;
                var depNamespace = dependencyType.Namespace;
                var depFullName = dependencyType.FullName;

                foreach (var prefix in forbiddenPrefixes)
                {
                    if ((depAssemblyName is not null && MatchesSegmentPrefix(depAssemblyName, prefix)) ||
                        (depNamespace is not null && MatchesSegmentPrefix(depNamespace, prefix)) ||
                        (depFullName is not null && MatchesTypePrefix(depFullName, prefix)))
                    {
                        violations.Add($"Type '{definedType.FullName}' depends on '{depFullName ?? dependencyType.Name}' in '{depAssemblyName}' (rule: '{prefix}').");
                    }
                }
            }
        }

        return violations.OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<string> FindAssemblyTypeViolations(
        Assembly assembly,
        Assembly forbiddenAssembly,
        HashSet<string> forbiddenTypeFullNames)
    {
        var violations = new HashSet<string>(StringComparer.Ordinal);

        foreach (var definedType in GetDefinedTypesSafely(assembly))
        {
            foreach (var dependencyType in CollectReferencedTypes(definedType))
            {
                if (dependencyType.Assembly == assembly)
                {
                    continue;
                }

                var fullName = dependencyType.FullName;
                if (dependencyType.Assembly == forbiddenAssembly ||
                    (fullName is not null && forbiddenTypeFullNames.Contains(fullName)))
                {
                    violations.Add($"Type '{definedType.FullName}' depends on forbidden type '{fullName ?? dependencyType.Name}'.");
                }
            }
        }

        return violations.OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<TypeInfo> GetDefinedTypesSafely(Assembly assembly)
    {
        try
        {
            return assembly.DefinedTypes;
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Select(t => t!.GetTypeInfo());
        }
    }

    private static HashSet<Type> CollectReferencedTypes(TypeInfo definedType)
    {
        var visited = new HashSet<Type>();

        AddUnwrappedTypes(definedType.BaseType, visited);

        foreach (var iface in definedType.GetInterfaces())
        {
            AddUnwrappedTypes(iface, visited);
        }

        CollectCustomAttributeTypes(definedType.CustomAttributes, visited);

        if (definedType.IsGenericTypeDefinition)
        {
            foreach (var genericParam in definedType.GetGenericArguments())
            {
                foreach (var constraint in genericParam.GetGenericParameterConstraints())
                {
                    AddUnwrappedTypes(constraint, visited);
                }
            }
        }

        foreach (var field in definedType.GetFields(DeclaredMemberFlags))
        {
            AddUnwrappedTypes(field.FieldType, visited);
            CollectCustomAttributeTypes(field.CustomAttributes, visited);
        }

        foreach (var property in definedType.GetProperties(DeclaredMemberFlags))
        {
            AddUnwrappedTypes(property.PropertyType, visited);
            CollectCustomAttributeTypes(property.CustomAttributes, visited);
            foreach (var indexParam in property.GetIndexParameters())
            {
                AddUnwrappedTypes(indexParam.ParameterType, visited);
                CollectCustomAttributeTypes(indexParam.CustomAttributes, visited);
            }
        }

        foreach (var evt in definedType.GetEvents(DeclaredMemberFlags))
        {
            AddUnwrappedTypes(evt.EventHandlerType, visited);
            CollectCustomAttributeTypes(evt.CustomAttributes, visited);
        }

        foreach (var ctor in definedType.GetConstructors(DeclaredMemberFlags))
        {
            InspectMethodBase(ctor, visited);
        }

        foreach (var method in definedType.GetMethods(DeclaredMemberFlags))
        {
            AddUnwrappedTypes(method.ReturnType, visited);
            CollectCustomAttributeTypes(method.ReturnParameter.CustomAttributes, visited);

            if (method.IsGenericMethodDefinition)
            {
                foreach (var genericParam in method.GetGenericArguments())
                {
                    foreach (var constraint in genericParam.GetGenericParameterConstraints())
                    {
                        AddUnwrappedTypes(constraint, visited);
                    }
                }
            }

            InspectMethodBase(method, visited);
        }

        return visited;
    }

    private static void InspectMethodBase(MethodBase methodBase, HashSet<Type> visited)
    {
        CollectCustomAttributeTypes(methodBase.CustomAttributes, visited);

        foreach (var parameter in methodBase.GetParameters())
        {
            AddUnwrappedTypes(parameter.ParameterType, visited);
            CollectCustomAttributeTypes(parameter.CustomAttributes, visited);
        }

        try
        {
            var body = methodBase.GetMethodBody();
            if (body is not null)
            {
                foreach (var local in body.LocalVariables)
                {
                    AddUnwrappedTypes(local.LocalType, visited);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            // Dynamic, abstract, or runtime-synthesized methods without IL bodies are safely ignored.
        }
    }

    private static void CollectCustomAttributeTypes(IEnumerable<CustomAttributeData> attributes, HashSet<Type> visited)
    {
        foreach (var attr in attributes)
        {
            AddUnwrappedTypes(attr.AttributeType, visited);

            foreach (var arg in attr.ConstructorArguments)
            {
                InspectAttributeArgument(arg, visited);
            }

            foreach (var namedArg in attr.NamedArguments)
            {
                InspectAttributeArgument(namedArg.TypedValue, visited);
            }
        }
    }

    private static void InspectAttributeArgument(CustomAttributeTypedArgument argument, HashSet<Type> visited)
    {
        AddUnwrappedTypes(argument.ArgumentType, visited);

        if (argument.Value is Type typeValue)
        {
            AddUnwrappedTypes(typeValue, visited);
        }
        else if (argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> nestedArgs)
        {
            foreach (var nested in nestedArgs)
            {
                InspectAttributeArgument(nested, visited);
            }
        }
    }

    private static void AddUnwrappedTypes(Type? type, HashSet<Type> visited)
    {
        if (type is null)
        {
            return;
        }

        if (type.IsByRef || type.IsPointer || type.IsArray)
        {
            AddUnwrappedTypes(type.GetElementType(), visited);
            return;
        }

        if (type.IsGenericParameter)
        {
            return;
        }

        if (!visited.Add(type))
        {
            return;
        }

        if (type.IsGenericType)
        {
            if (!type.IsGenericTypeDefinition)
            {
                AddUnwrappedTypes(type.GetGenericTypeDefinition(), visited);
            }

            foreach (var genericArg in type.GetGenericArguments())
            {
                AddUnwrappedTypes(genericArg, visited);
            }
        }
    }

    private static bool MatchesSegmentPrefix(string candidate, string prefix) =>
        string.Equals(candidate, prefix, StringComparison.Ordinal) ||
        candidate.StartsWith(prefix + ".", StringComparison.Ordinal);

    private static bool MatchesTypePrefix(string typeFullName, string prefix) =>
        string.Equals(typeFullName, prefix, StringComparison.Ordinal) ||
        typeFullName.StartsWith(prefix + ".", StringComparison.Ordinal) ||
        typeFullName.StartsWith(prefix + "+", StringComparison.Ordinal) ||
        typeFullName.StartsWith(prefix + "`", StringComparison.Ordinal);
}
