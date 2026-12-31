// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Commerce.Holons;

/// <summary>
/// Ambient capability token authorizing mutations to <c>Commerce*</c> holons through
/// <see cref="CommerceHolonStoreGuard"/>. Only <see cref="CommerceHolonProjector"/>
/// (and approved commerce command writers) should call <see cref="Enter"/>.
/// </summary>
public static class CommerceHolonWriteScope
{
    private static readonly AsyncLocal<int> Depth = new();

    public static bool IsActive => Depth.Value > 0;

    public static IDisposable Enter()
    {
        Depth.Value++;
        return new ScopeToken();
    }

    private sealed class ScopeToken : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Depth.Value > 0)
                Depth.Value--;
        }
    }
}
