using Miningcore.Extensions;
using Miningcore.Stratum;
using NBitcoin;

namespace Miningcore.Blockchain.Bitcoin;

internal sealed class ObtcJob : BitcoinJob
{
    private readonly ObtcChain chain;
    private static readonly byte[] ExpiryPrefix = { 0x6a, 0x25, 0x4f, 0x45, 0x58, 0x50, 0x01 }; // OEXP v1
    private static readonly byte[] WitnessPrefix = { 0x6a, 0x24, 0xaa, 0x21, 0xa9, 0xed };

    internal ObtcJob(ObtcChain chain)
    {
        this.chain = chain;
    }

    protected override byte[] SerializeOutputTransaction(Transaction tx)
    {
        if(!BlockTemplate.HasCoinbaseValue || BlockTemplate.CoinbaseValue < 0)
            throw new FormatException("Invalid or missing OBTC coinbasevalue");

        // Preserve the template's coinbasevalue (already includes REAP fees)
        // and the unmodified transaction order used by BitcoinJob.
        var expiry = BlockTemplate.DefaultExpiryCommitment;
        if(expiry != null)
        {
            var script = Convert.FromHexString(expiry);
            if(script.Length != 39 || !script.AsSpan().StartsWith(ExpiryPrefix))
                throw new FormatException("Invalid OBTC default_expiry_commitment");

            tx.Outputs.Add(Money.Zero, new Script(script));
        }
        else if(BlockTemplate.Height >= chain.ExpiryHeight)
            throw new FormatException("Missing mandatory OBTC default_expiry_commitment");

        // obtcd returns a 32-byte digest here, unlike the complete OEXP script.
        // Also accept the BIP145 script representation when provided.
        if(BlockTemplate.DefaultWitnessCommitment != null)
        {
            var script = Convert.FromHexString(BlockTemplate.DefaultWitnessCommitment);
            if(script.Length == 32)
                script = WitnessPrefix.Concat(script).ToArray();
            if(script.Length != 38 || !script.AsSpan().StartsWith(WitnessPrefix))
                throw new FormatException("Invalid OBTC default_witness_commitment");

            tx.Outputs.Add(Money.Zero, new Script(script));
        }
        else if(BlockTemplate.Transactions.Any(t => t.TxId != null && t.Hash != null && t.TxId != t.Hash))
            throw new FormatException("Missing OBTC witness commitment for witness transactions");

        using var buffer = new MemoryStream();
        var outputs = tx.Outputs.ToArray();
        new BitcoinStream(buffer, true).ReadWrite(ref outputs);
        return buffer.ToArray();
    }

    protected override byte[] SerializeBlock(byte[] header, byte[] coinbase)
    {
        // Stratum miners hash the stripped transaction. Only the full block
        // includes the BIP141 witness reserved value used by obtcd.
        if(BlockTemplate.DefaultWitnessCommitment != null)
        {
            var tx = Transaction.Load(coinbase, network);
            tx.Inputs[0].WitScript = new WitScript(new[] { new byte[32] });
            coinbase = tx.ToBytes();
        }

        return base.SerializeBlock(header, coinbase);
    }

    public override (Share Share, string BlockHex) ProcessShare(StratumConnection worker,
        string extraNonce2, string nTime, string nonce, string versionBits = null)
    {
        // A variable-size extra nonce would move the output count in the
        // serialized coinbase and could consume a coordinated single attempt.
        var extraNonce1 = worker.ContextAs<BitcoinWorkerContext>().ExtraNonce1;
        if(extraNonce2 == null || extraNonce1.Length + extraNonce2.Length != extraNoncePlaceHolderLength * 2 ||
            !extraNonce2.All(Uri.IsHexDigit))
            throw new StratumException(StratumError.Other, "Invalid OBTC extra nonce");

        return base.ProcessShare(worker, extraNonce2, nTime, nonce, versionBits);
    }

    // Exercise the same coinbase, merkle and wire paths before broadcasting
    // work. Proposal mode checks the candidate without requiring proof of work.
    internal string BuildProposal()
    {
        var coinbase = SerializeCoinbase(new string('0', extraNoncePlaceHolderLength * 2), string.Empty);
        Span<byte> hash = stackalloc byte[32];
        coinbaseHasher.Digest(coinbase, hash);
        var header = SerializeHeader(hash, BlockTemplate.CurTime, 0, null, null);
        return SerializeBlock(header, coinbase).ToHexString();
    }
}
