using CodeXUsageFloat.Models;

namespace CodeXUsageFloat.Services;

public interface IUsageProvider
{
    Task<UsageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default);
    Task<LoginStatus> GetLoginStatusAsync(CancellationToken cancellationToken = default);
    Task StartLoginAsync(CancellationToken cancellationToken = default);
    Task LogoutAsync(CancellationToken cancellationToken = default);
}
