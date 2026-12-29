using Autofac;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Stratum;
using Miningcore.Time;
using NLog;

namespace Miningcore.Blockchain.Bitcoin;

internal sealed class ObtcJobManager : BitcoinJobManager
{
    public ObtcJobManager(IComponentContext ctx, IMasterClock clock, IMessageBus messageBus,
        IExtraNonceProvider extraNonceProvider) : base(ctx, clock, messageBus, extraNonceProvider)
    {
    }

    private ObtcChain chain;
    private int submitted;

    // obtcd provides peer counts via getinfo and has no getnetworkinfo RPC.
    protected override string NetworkInfoCommand => BitcoinCommands.GetInfo;

    protected override object[] GetBlockTemplateParams() => new object[]
    {
        new { rules = new[] { "segwit" }, capabilities = new[] { "coinbasevalue" } }
    };

    protected override async Task<bool> AreDaemonsHealthyAsync(CancellationToken ct)
    {
        var info = await rpc.ExecuteAsync<BlockchainInfo>(logger, BitcoinCommands.GetBlockchainInfo, ct);
        if(info.Error != null || info.Response == null)
        {
            logger.Warn(() => $"OBTC getblockchaininfo failed: {info.Error?.Message}");
            return false;
        }

        chain = ObtcChain.FromName(info.Response.Chain);
        return true;
    }

    protected override Task<bool> AreDaemonsConnectedAsync(CancellationToken ct) =>
        chain.Name == "obtcregtest" ? Task.FromResult(true) : base.AreDaemonsConnectedAsync(ct);

    protected override async Task PostStartInitAsync(CancellationToken ct)
    {
        if(clusterConfig.PaymentProcessing?.Enabled == true && poolConfig.PaymentProcessing?.Enabled == true)
            throw new PoolStartupException("OBTC mining requires payment processing disabled", poolConfig.Id);

        network = chain.WireNetwork;
        if(!await ValidateAddressAsync(poolConfig.Address, ct))
            throw new PoolStartupException($"Invalid {chain.Name} payout address", poolConfig.Id);

        poolAddressDestination = chain.DecodeAddress(poolConfig.Address);
        BlockchainStats.NetworkType = chain.Name;
        BlockchainStats.RewardType = "POW";
        PostChainIdentifyConfigure();

        // No wallet RPCs or empty submitblock probes on an obtcd node.
        await StartJobUpdatesAsync(ct);
    }

    protected override BitcoinJob CreateJob() => new ObtcJob(chain);

    protected override async Task<(bool IsNew, bool Force)> UpdateJob(CancellationToken ct, bool forceUpdate,
        string via = null, string json = null)
    {
        if(Volatile.Read(ref submitted) != 0)
            return (false, false);

        // A failed forced refresh in the Bitcoin manager can rebroadcast
        // previous work. Publish only a newly validated OBTC template.
        var previous = currentJob;
        var update = await base.UpdateJob(ct, forceUpdate, via, json);
        return currentJob != previous && Volatile.Read(ref submitted) == 0 ? update : (false, false);
    }

    protected override async Task<bool> ValidateJobAsync(BitcoinJob job, CancellationToken ct)
    {
        var proposal = ((ObtcJob) job).BuildProposal();
        var check = await rpc.ExecuteAsync<object>(logger, BitcoinCommands.GetBlockTemplate, ct,
            new object[] { new { mode = "proposal", data = proposal } });

        if(check.Error != null || check.Response != null)
        {
            logger.Warn(() => $"OBTC proposal rejected at {job.BlockTemplate.Height}: {check.Error?.Message ?? check.Response?.ToString()}");
            return false;
        }

        // Keep older jobs only while the parent remains the same.
        lock(jobLock)
            validJobs.RemoveAll(old => old.BlockTemplate.PreviousBlockhash != job.BlockTemplate.PreviousBlockhash);

        logger.Debug(() => $"OBTC proposal accepted at {job.BlockTemplate.Height}");
        return true;
    }

    protected override async Task<SubmitResult> SubmitBlockAsync(Share share, string blockHex, CancellationToken ct)
    {
        // Reserve the single attempt before I/O, even on rejection, timeout
        // or simultaneous shares from multiple connections.
        if(extraPoolConfig?.ObtcSingleBlock == true)
        {
            if(Interlocked.Exchange(ref submitted, 1) != 0)
                throw new StratumException(StratumError.Other, "OBTC single-block limit reached");

            logger.Info(() => "OBTC single-block attempt reserved. Stop the worker before restarting this pool.");
        }

        logger.Info(() => $"Submitting block {share.BlockHeight} [{share.BlockHash}]");
        var submit = await rpc.ExecuteAsync<object>(logger, BitcoinCommands.SubmitBlock, ct, new[] { blockHex });
        if(submit.Error != null || submit.Response != null)
        {
            logger.Warn(() => $"OBTC block {share.BlockHash} rejected: {submit.Error?.Message ?? submit.Response?.ToString()}");
            return new SubmitResult(false, null);
        }

        // A null submission can also mean a queued orphan. Query after
        // submitblock finishes and require membership in the active chain.
        var result = await rpc.ExecuteAsync<Block>(logger, BitcoinCommands.GetBlock, ct, new object[] { share.BlockHash, 1 });
        var block = result.Response;
        if(result.Error != null || block == null || block.Hash != share.BlockHash || block.Height != share.BlockHeight ||
            block.Confirmations < 1 || string.IsNullOrEmpty(block.Transactions?.FirstOrDefault()))
        {
            logger.Warn(() => $"OBTC block {share.BlockHash} not confirmed on active chain: {result.Error?.Message}");
            return new SubmitResult(false, null);
        }

        return new SubmitResult(true, block.Transactions[0]);
    }
}
