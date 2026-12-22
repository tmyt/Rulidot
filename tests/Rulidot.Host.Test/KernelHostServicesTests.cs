namespace Rulidot.Host.Test;

public class KernelHostServicesTests
{
    [Fact]
    public void ModulesChooseTheirOwnCpuBindings()
    {
        var services = new KernelHostServices();
        Func<string, Delegate> first = _ => new Func<int>(() => 1);
        Func<string, Delegate> second = _ => new Func<int>(() => 2);
        Func<string, Delegate> other = _ => new Func<int>(() => 3);
        services.Register("example", 0, first);
        services.Register("example", 1, second);
        services.Register("other", 1, other);

        Assert.Same(first, services.For("example", 0));
        Assert.Same(second, services.For("example", 1));
        Assert.Same(other, services.For("other", 1));
        Assert.Null(services.For("other", 0));
        Assert.Null(services.For("example", 2));
        Assert.Null(services.For("Example", 0));
        Assert.Throws<ArgumentException>(() => services.Register("example", 0, other));
        Assert.Same(first, services.For("example", 0));
    }
}
