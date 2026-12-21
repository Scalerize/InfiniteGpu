namespace InfiniteGPU.Backend.Shared.Services;

public interface IJwtSessionCache
{
    void Invalidate(string userId);
}
