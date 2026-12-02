using System.Text.Json;

namespace AZOA.WebAPI.Providers.Blockchain.Algorand;

/// <summary>
/// Boot guard: an Algorand endpoint configured under Devnet or Testnet must not be a mainnet node.
/// See Providers/Blockchain/Algorand/AGENTS.md section network-guard.
/// </summary>
public static class AlgorandNetworkGuard
{
    public const string MainnetGenesisId = "mainnet-v1.0";

    /// <summary>
    /// Throws when any enabled non-Mainnet Algorand endpoint reports the mainnet genesis id. An
    /// unreachable node is logged, not fatal: only positive evidence of mainnet blocks the boot.
    /// </summary>
    public static async Task EnsureNoMainnetBehindTestNetworksAsync(
        IConfiguration configuration, ILogger logger, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var blockchain = configuration.GetSection("Blockchain").Get<AZOA.WebAPI.Core.BlockchainConfig>();
        if (blockchain is null || string.Equals(blockchain.Mode, "Simulated", StringComparison.OrdinalIgnoreCase))
            return;

        var algorand = blockchain.Chains.FirstOrDefault(chain =>
            string.Equals(chain.ChainType, "Algorand", StringComparison.OrdinalIgnoreCase));
        if (algorand is null)
            return;

        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(10);
        foreach (var (name, network) in new[] { ("Devnet", algorand.Devnet), ("Testnet", algorand.Testnet) })
        {
            if (!network.IsEnabled || string.IsNullOrWhiteSpace(network.NodeUrl))
                continue;

            string? genesisId;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, network.NodeUrl.TrimEnd('/') + "/v2/transactions/params");
                if (!string.IsNullOrWhiteSpace(network.ApiToken))
                    request.Headers.Add("X-Algo-API-Token", network.ApiToken);
                using var response = await client.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                genesisId = document.RootElement.TryGetProperty("genesis-id", out var id) ? id.GetString() : null;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
            {
                logger.LogWarning("Could not verify the genesis id of Algorand {Network}: {Reason}", name, exception.GetType().Name);
                continue;
            }

            if (string.Equals(genesisId, MainnetGenesisId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Blockchain:Chains Algorand {name} points at a node whose genesis id is '{MainnetGenesisId}'. " +
                    "Mainnet may only be configured under the Mainnet network entry.");
        }
    }
}
