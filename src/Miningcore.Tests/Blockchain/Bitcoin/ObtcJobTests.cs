using System;
using System.Linq;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Configuration;
using Miningcore.Tests.Util;
using NBitcoin;
using Newtonsoft.Json.Linq;
using Xunit;
using Block = NBitcoin.Block;
using Transaction = NBitcoin.Transaction;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class ObtcJobTests : TestBase
{
    private const string KeyHash = "4a14324097cbcb65d0ede0d3c1cd6637eebc1ee2";
    private const string WitnessKey = "obtct1qfg2rysyhe09kt58durfurntxxlhtc8hzmtsqry";
    private const string Root = "4a14324097cbcb65d0ede0d3c1cd6637eebc1ee2a3bef380d6be0f6403be640e";
    private const string Expiry = "6a254f45585001" + Root;

    private static BlockTemplate Template(uint height = 145) => new()
    {
        Height = height,
        PreviousBlockhash = Root,
        Version = 0x20000000,
        Bits = "207fffff",
        Target = "7fffff" + new string('0', 58),
        CurTime = 1700000000,
        CoinbaseValue = 6500010000,
        Transactions = Array.Empty<BitcoinBlockTransaction>(),
        DefaultExpiryCommitment = Expiry
    };

    private static BitcoinJob CreateJob(BlockTemplate template, string chainName = "obtctestnet", bool bitcoin = false)
    {
        var chain = ObtcChain.FromName(chainName);
        var coin = (BitcoinTemplate) ModuleInitializer.CoinTemplates[bitcoin ? "bitcoin" : "organicbitcoin"];
        var clock = new MockMasterClock { CurrentTime = DateTimeOffset.FromUnixTimeSeconds(template.CurTime).UtcDateTime };
        var job = bitcoin ? new BitcoinJob() : new ObtcJob(chain);
        job.Init(template, "1", new PoolConfig { Template = coin }, null, new ClusterConfig(), clock,
            new WitKeyId(Convert.FromHexString(KeyHash)), chain.WireNetwork, false, coin.ShareMultiplier,
            coin.CoinbaseHasherValue, coin.HeaderHasherValue, coin.BlockHasherValue);
        return job;
    }

    private static Transaction StratumCoinbase(BitcoinJob job)
    {
        var args = (object[]) job.GetJobParams(true);
        var bytes = Convert.FromHexString($"{args[2]}0000000000000000{args[3]}");
        return Transaction.Load(bytes, Network.TestNet);
    }

    [Fact]
    public void SeparateFromBitcoinAndOpticalBitcoin()
    {
        var coin = (BitcoinTemplate) ModuleInitializer.CoinTemplates["organicbitcoin"];
        var optical = (BitcoinTemplate) ModuleInitializer.CoinTemplates["opticalbitcoin"];
        Assert.Equal(coin.Symbol, optical.Symbol);
        Assert.Equal(BitcoinSubfamily.OrganicBitcoin, coin.Subfamily);
        Assert.Equal(BitcoinSubfamily.None, optical.Subfamily);
        Assert.Equal("Sha256D", coin.GetAlgorithmName());
        Assert.NotEqual(coin.GetAlgorithmName(), optical.GetAlgorithmName());
        Assert.Single(StratumCoinbase(CreateJob(Template(), bitcoin: true)).Outputs);
    }

    [Theory]
    [InlineData("obtctestnet", 100)]
    [InlineData("obtcregtest", 110)]
    [InlineData("obtcmainnet", 1002016)]
    public void RejectMissingCommitmentFromActivation(string chain, uint height)
    {
        var template = Template(height - 1);
        template.DefaultExpiryCommitment = null;
        Assert.Single(StratumCoinbase(CreateJob(template, chain)).Outputs);
        template.Height++;
        Assert.Throws<FormatException>(() => CreateJob(template, chain));
    }

    [Theory]
    [InlineData("")]
    [InlineData(Root)]
    [InlineData("6a" + Expiry)]
    [InlineData("6a254f45585002" + Root)]
    [InlineData("6a254f45585101" + Root)]
    [InlineData("6a254f45585001" + Root + "0")]
    [InlineData("zz254f45585001" + Root)]
    public void RejectMalformedExpiryScript(string script)
    {
        var template = Template();
        template.DefaultExpiryCommitment = script;
        Assert.Throws<FormatException>(() => CreateJob(template));
    }

    [Fact]
    public void RequireExplicitCoinbaseValue()
    {
        var json = JObject.FromObject(Template());
        json.Remove(nameof(BlockTemplate.CoinbaseValue));
        var template = json.ToObject<BlockTemplate>();
        Assert.False(template.HasCoinbaseValue);
        Assert.Throws<FormatException>(() => CreateJob(template));
        template.CoinbaseValue = 0;
        Assert.True(template.HasCoinbaseValue);
        Assert.Equal(Money.Zero, StratumCoinbase(CreateJob(template)).Outputs[0].Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Root)]
    [InlineData("6a24aa21a9ed" + Root)]
    public void PreserveRewardAndCommitmentsInStratumAndBlock(string witness)
    {
        var template = Template();
        template.DefaultWitnessCommitment = witness;
        var job = (ObtcJob) CreateJob(template);
        var stripped = StratumCoinbase(job);
        var block = Block.Load(Convert.FromHexString(job.BuildProposal()), Network.TestNet);
        var full = Assert.Single(block.Transactions);
        Assert.Equal(stripped.GetHash(), full.GetHash());
        Assert.Equal(stripped.GetHash(), block.Header.HashMerkleRoot);
        Assert.False(stripped.HasWitness);
        Assert.Equal(witness != null, full.HasWitness);
        Assert.Equal(witness == null ? 2 : 3, stripped.Outputs.Count);
        Assert.Equal(template.CoinbaseValue, stripped.Outputs[0].Value.Satoshi);
        Assert.Equal("0014" + KeyHash, stripped.Outputs[0].ScriptPubKey.ToHex());
        Assert.All(stripped.Outputs.Skip(1), output => Assert.Equal(Money.Zero, output.Value));
        Assert.Equal(Expiry, stripped.Outputs[1].ScriptPubKey.ToHex());
        if(witness != null)
        {
            Assert.Equal("6a24aa21a9ed" + Root, stripped.Outputs[2].ScriptPubKey.ToHex());
            Assert.Equal(new byte[32], Assert.Single(full.Inputs[0].WitScript.Pushes));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("deadbeef")]
    [InlineData("6a24aa21a9ee" + Root)]
    public void RejectBadWitnessData(string witness)
    {
        var template = Template();
        template.Transactions = new[] { new BitcoinBlockTransaction { TxId = Root, Hash = new string('0', 64) } };
        template.DefaultWitnessCommitment = witness;
        Assert.Throws<FormatException>(() => CreateJob(template));
    }

    [Theory]
    [InlineData("obtctestnet", "nawrTjJ7Kcdk4hHKY9XB7QF6wxGRgYcYUQ", "76a914" + KeyHash + "88ac")]
    [InlineData("obtctestnet", "2TDPkz9umUw7raJfdtRVmfSNdNNzyuehDoV", "a914" + KeyHash + "87")]
    [InlineData("obtctestnet", WitnessKey, "0014" + KeyHash)]
    [InlineData("obtctestnet", "obtct1qft5p2uhsdcdc3l2ua4ap5qqfg4pjaqlp250x7us7a8qqhrxrxfsqxlmf03",
        "00204ae81572f06e1b88fd5ced7a1a000945432e83e1551e6f721ee9c00b8cc33260")]
    [InlineData("obtctestnet", "obtct1p2r4zzd8uwlnll6ztsgc3pc50mnyux4nw259auzt8gmlc3exn8sjqs3j9jg",
        "512050ea2134fc77e7ffe84b823110e28fdcc9c3566e550bde096746ff88e4d33c24")]
    [InlineData("obtcregtest", "nzHTSqbQ2o6ct8RQZZrVbXWtaTXNQDQQ5c", "76a914" + KeyHash + "88ac")]
    [InlineData("obtcmainnet", "obtc1qfg2rysyhe09kt58durfurntxxlhtc8hz2jwcr9", "0014" + KeyHash)]
    public void DecodePayoutForMatchingChain(string chain, string address, string script)
    {
        Assert.Equal(script, ObtcChain.FromName(chain).DecodeAddress(address).ScriptPubKey.ToHex());
    }

    [Fact]
    public void RefuseMismatchedChainsAndAddresses()
    {
        Assert.Throws<ArgumentException>(() => ObtcChain.FromName("test"));
        Assert.Throws<ArgumentException>(() => ObtcChain.FromName("obtcmainnet72h"));
        Assert.Throws<FormatException>(() => ObtcChain.FromName("obtcmainnet").DecodeAddress(WitnessKey));
        Assert.Throws<FormatException>(() => ObtcChain.FromName("obtctestnet").DecodeAddress("nzHTSqbQ2o6ct8RQZZrVbXWtaTXNQDQQ5c"));
    }

    [Fact]
    public void RefuseInvalidTaprootOutputKey()
    {
        // Well-formed Bech32m, but the witness program is not an output key.
        Assert.Throws<ArgumentException>(() => ObtcChain.FromName("obtctestnet")
            .DecodeAddress("obtct1pfg2rysyhe09kt58durfurntxxlhtc8hz5wl08qxkhc8kgqa7vs8quw74hx"));
    }
}
