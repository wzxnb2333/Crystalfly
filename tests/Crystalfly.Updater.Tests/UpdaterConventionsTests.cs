using System.Reflection;
using System.Runtime.CompilerServices;
using Crystalfly.Updater;

namespace Crystalfly.Updater.Tests;

public sealed class UpdaterConventionsTests
{
    [Fact]
    public void Updater_async_methods_use_Async_suffix()
    {
        var violations = new List<string>();
        foreach (var type in typeof(UpdaterOptions).Assembly.GetTypes())
        {
            if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                continue;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (var method in type.GetMethods(flags))
            {
                if (method.IsSpecialName
                    || method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                    || !method.IsDefined(typeof(AsyncStateMachineAttribute), inherit: false)
                    || string.Equals(method.Name, "Main", StringComparison.Ordinal)
                    || method.Name.StartsWith("<", StringComparison.Ordinal)
                    || !Equals(method.GetBaseDefinition(), method))
                {
                    continue;
                }

                var returnType = method.ReturnType;
                var returnsAwaitable = returnType == typeof(Task)
                    || returnType == typeof(ValueTask)
                    || (returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(Task<>)
                        || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)));

                if (returnsAwaitable && !method.Name.EndsWith("Async", StringComparison.Ordinal))
                {
                    violations.Add($"{type.FullName}.{method.Name}");
                }
            }
        }

        Assert.Empty(violations);
    }
}
