using System;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using WalletWasabi.IntegrationTests.Infrastructure;
using WalletWasabi.Services;
using WalletWasabi.Wallets;
using Xunit;

namespace WalletWasabi.IntegrationTests.SyncTests;

/// <summary>
/// Reproduces the post-IBD stall: WalletFilterProcessor starts while HashesLeft is still
/// above the catch-up gate, then the production P2P synchronizer reaches tip.
/// Scanning and matching-block download must follow; they did not when the processor
/// waited on a SynchronizationStatusChanged that never fired.
/// </summary>
[Collection("Integration tests")]
public class WalletFilterProcessorIbdTests
{
	private readonly IntegrationTestFixture _fixture;

	public WalletFilterProcessorIbdTests(IntegrationTestFixture fixture)
	{
		_fixture = fixture;
	}

	[Fact(Timeout = 600_000)] // 10 minutes — mine ~2000 blocks and P2P-sync their filters
	public async Task WalletFilterProcessor_StartsDuringIbd_ProcessesFiltersAndDownloadsMatchingBlock()
	{
		await using var env = await RegTestEnvironment.CreateAsync(_fixture);
		var cancellationToken = TestContext.Current.CancellationToken;
		var heightBefore = await env.RpcClient.GetBlockCountAsync(cancellationToken);

		Wallet? wallet = null;
		try
		{
			var keyManager = env.CreateKeyManager();
			wallet = env.CreateWallet(keyManager);

			var receiveKey = keyManager.GetNextReceiveKey("IBD funding");
			var receiveAddress = receiveKey.GetP2wpkhAddress(env.Network);
			await env.FundAddressAsync(receiveAddress, Money.Coins(1m), confirmations: 1);

			const int minHashesLeft = 2001;
			var tipHeight = await env.RpcClient.GetBlockCountAsync(cancellationToken);
			var blocksToMine = minHashesLeft - tipHeight;
			if (blocksToMine > 0)
			{
				await env.RpcClient.GenerateAsync(blocksToMine, cancellationToken);
				tipHeight = await env.RpcClient.GetBlockCountAsync(cancellationToken);
			}

			env.FilterHeaderChain.SetServerTipHeight((uint)tipHeight);
			Assert.True(env.FilterHeaderChain.HashCount > 0);
			Assert.True(env.FilterHeaderChain.HashesLeft > 2000);

			var timeout = TimeSpan.FromMinutes(8);
			var filterProcessed = env.WaitForEventsAsync<FilterProcessed>(1, timeout);
			var blockDownloaded = env.WaitForEventsAsync<BlockDownloaded>(1, timeout);

			// Processor first, while HashesLeft is still above the gate. Wallet.StartAsync would
			// return early if P2P reports AlreadyOnBestBlock at the genesis filter tip.
			await wallet.WalletFilterProcessor.StartAsync(cancellationToken);
			var syncTask = env.SyncFiltersP2PAsync(cancellationToken, tipHeight);
			await Task.WhenAll(syncTask, filterProcessed, blockDownloaded);

			await env.WaitForConditionAsync(
				() => (uint)keyManager.GetBestHeight() == (uint)tipHeight,
				timeout);

			Assert.NotEmpty(await filterProcessed);
			Assert.NotEmpty(await blockDownloaded);

			var filterTip = env.FilterStore.GetTip();
			Assert.NotNull(filterTip);
			Assert.Equal((uint)tipHeight, (uint)filterTip.Header.Height);
			Assert.Equal((uint)tipHeight, (uint)keyManager.GetBestHeight());
		}
		finally
		{
			if (wallet is not null)
			{
				await wallet.StopAsync(CancellationToken.None);
			}

			var heightAfter = await env.RpcClient.GetBlockCountAsync(CancellationToken.None);
			if (heightAfter > heightBefore)
			{
				var firstExtraBlock = await env.RpcClient.GetBlockHashAsync(heightBefore + 1, CancellationToken.None);
				await env.RpcClient.InvalidateBlockAsync(firstExtraBlock, CancellationToken.None);
			}
		}
	}
}
