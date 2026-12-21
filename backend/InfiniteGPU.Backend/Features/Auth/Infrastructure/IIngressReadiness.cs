namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

public interface IIngressReadiness
{
    bool IsVerified { get; }
}

internal sealed class StaticIngress : IIngressReadiness
{
    public bool IsVerified => true;
}
