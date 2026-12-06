using NVKDrive.Application.Dispatching;
using NVKDrive.Application.Storage;
using NVKDrive.Application.Tools;

namespace NVKDrive.Core.Tests.Application.Dispatching;

public sealed class ToolRegistryTests
{
    [Fact]
    public void test_resolve_registered_operation_returns_original_factory()
    {
        var registry = new ToolRegistry();
        Func<IToolSession, ITool<string, int>> factory = _ => throw new InvalidOperationException();
        registry.Register("book", factory);

        var result = registry.Resolve<string, int>("book");

        Assert.Same(factory, Assert.IsType<ToolResult<Func<IToolSession, ITool<string, int>>>.Success>(result).Value);
    }

    [Fact]
    public void test_resolve_missing_operation_returns_unknown_operation()
    {
        var registry = new ToolRegistry();

        var result = registry.Resolve<string, int>("missing");

        var failure = Assert.IsType<ToolResult<Func<IToolSession, ITool<string, int>>>.Failure>(result);
        Assert.Equal("UNKNOWN_OPERATION", failure.Error.Code);
    }

    [Fact]
    public void test_register_duplicate_operation_preserves_original_factory()
    {
        var registry = new ToolRegistry();
        Func<IToolSession, ITool<string, int>> factory = _ => throw new InvalidOperationException();
        registry.Register("book", factory);

        var registerDuplicate = () => registry.Register<string, int>("book", _ => throw new NotSupportedException());

        Assert.Throws<InvalidOperationException>(registerDuplicate);
        var original = Assert.IsType<ToolResult<Func<IToolSession, ITool<string, int>>>.Success>(
            registry.Resolve<string, int>("book"));
        Assert.Same(factory, original.Value);
    }

    [Fact]
    public void test_resolve_with_incompatible_types_rejects_resolution()
    {
        var registry = new ToolRegistry();
        registry.Register<string, int>("book", _ => throw new InvalidOperationException());

        var resolve = () => registry.Resolve<int, int>("book");

        Assert.Throws<InvalidOperationException>(() => { resolve(); });
    }
}
