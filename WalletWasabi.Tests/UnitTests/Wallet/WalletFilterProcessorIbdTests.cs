using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NBitcoin;
using WalletWasabi.Backend.Models;
using WalletWasabi.BitcoinP2p;
using WalletWasabi.Blockchain.Blocks;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Blockchain.TransactionProcessing;
using WalletWasabi.Blockchain.Transactions;
using WalletWasabi.Helpers;
using WalletWasabi.Logging;
using WalletWasabi.Services;
using WalletWasabi.Stores;
using WalletWasabi.Tests.Helpers;
using WalletWasabi.Wallets;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Wallet;

/// <summary>
/// After IBD the loading screen's block counter stays at 0 (Coinjoiner21 / Carti-it on #14986).
/// <see cref="WalletFilterProcessor"/> waits for <see cref="SynchronizationStatusChanged"/>,
/// which is only published on <see cref="FiltersResponse.AlreadyOnBestBlock"/>.
/// P2P at the same height returns retry instead, so scanning never starts.
/// </summary>
public class WalletFilterProcessorIbdTests(ITestOutputHelper output)
{
	[Fact]
	public async Task P2pProvider_AtTip_ReturnsAlreadyOnBestBlock()
	{
		var blockHeaders = new ConcurrentChain(Network.RegTest);
		var filterHeaders = new FilterHeaderChain();
		filterHeaders.AppendTip(new SmartHeader(blockHeaders.Genesis.HashBlock, uint256.One, 0, DateTimeOffset.UtcNow));
		var syncState = new FilterSynchronizationState(blockHeaders, filterHeaders, 0);

		var result = await FilterProviders
			.CreateBitcoinP2pFilterProvider(filterHeaders, blockHeaders, syncState)
			(0, blockHeaders.Genesis.HashBlock, CancellationToken.None);

		Proof($"P2P at tip got {Describe(result)}  want AlreadyOnBestBlock");
		Assert.True(result.IsOk);
		Assert.IsType<FiltersResponse.AlreadyOnBestBlock>(result.Value);
	}

	[Fact]
	public async Task WalletFilterProcessor_StartedDuringIbd_ScansAfterP2pCatchUp()
	{
		var workDir = await Common.GetEmptyWorkDirAsync();
		var eventBus = new EventBus();
		var filterHeaders = new FilterHeaderChain();
		using var filterStore = new FilterStore(Path.Combine(workDir, "IndexStore"), Network.RegTest, filterHeaders, eventBus);
		await filterStore.InitializeAsync(0, CancellationToken.None);

		using var txStore = new AllTransactionStore(SqliteStorageHelper.InMemoryDatabase, Network.RegTest);
		await txStore.InitializeAsync();

		var keyManager = KeyManager.CreateNew(out _, "password", Network.RegTest);
		keyManager.SetBestHeight(0, toFile: false);
		var transactionProcessor = new TransactionProcessor(txStore, null, keyManager, Money.Coins(0.0001m), eventBus);

		var blockHeaders = new ConcurrentChain(Network.RegTest);
		Mine(blockHeaders);
		filterHeaders.SetServerTipHeight(5_000);
		Proof($"IBD running  hashesLeft={filterHeaders.HashesLeft}  walletHeight={keyManager.GetBestHeight()}");

		var scanned = new TaskCompletionSource();
		using var onScanned = eventBus.Subscribe<FilterProcessed>(_ => scanned.TrySetResult());

		using var processor = new WalletFilterProcessor(keyManager, txStore, filterStore, filterHeaders, transactionProcessor, (_, _) => Task.FromResult<Block?>(null), eventBus);
		await processor.StartAsync(CancellationToken.None);
		await Task.Delay(300);

		await filterStore.AddNewFiltersAsync(
		[
			new FilterModel(
				new SmartHeader(blockHeaders.Tip.HashBlock, uint256.One, 1, DateTimeOffset.UtcNow),
				new GolombRiceFilter(Convert.FromHexString("014756c0")))
		]);
		filterHeaders.SetServerTipHeight(filterHeaders.TipHeight);
		Proof($"IBD done     hashesLeft={filterHeaders.HashesLeft}  filterTip={filterHeaders.TipHeight}");

		var storeTip = filterStore.GetTip()!;
		var generate = Synchronizer.CreateFilterGenerator(
			FilterProviders.CreateBitcoinP2pFilterProvider(filterHeaders, blockHeaders, new FilterSynchronizationState(blockHeaders, filterHeaders, storeTip.Header.Height)),
			filterStore,
			filterHeaders,
			eventBus);

		using var generateCts = new CancellationTokenSource();
		var generateTask = generate(Unit.Instance, generateCts.Token);
		await Task.WhenAny(scanned.Task, Task.Delay(2_000));
		generateCts.Cancel();
		Proof($"scanned={scanned.Task.IsCompleted}  walletHeight={keyManager.GetBestHeight()}  want FilterProcessed");

		await processor.StopAsync(CancellationToken.None);

		Assert.True(scanned.Task.IsCompleted, "P2P catch-up should unblock filter scanning");
	}

	private static void Mine(ConcurrentChain chain)
	{
		var header = Network.RegTest.Consensus.ConsensusFactory.CreateBlockHeader();
		header.HashPrevBlock = chain.Tip.HashBlock;
		chain.SetTip(new ChainedBlock(header, header.GetHash(), chain.Tip));
	}

	private void Proof(string line)
	{
		Logger.LogInfo($"PROOF {line}");
		output.WriteLine($"PROOF {line}");
	}

	private static string Describe(Result<FiltersResponse, TimeSpan> result) =>
		result.IsOk ? result.Value.GetType().Name : $"retry {result.Error.TotalSeconds}s";
}
