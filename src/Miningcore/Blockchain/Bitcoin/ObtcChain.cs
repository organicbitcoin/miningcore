using NBitcoin;
using NBitcoin.DataEncoders;

namespace Miningcore.Blockchain.Bitcoin;

// Only use the Bitcoin network for wire serialization. OBTC addresses and
// activation heights come from obtcd/chaincfg/params_obtc.go, not NBitcoin.
internal sealed record ObtcChain(string Name, Network WireNetwork, string Hrp,
    byte PubKeyPrefix, byte ScriptPrefix, uint ExpiryHeight)
{
    internal static ObtcChain FromName(string name) => name switch
    {
        "obtctestnet" => new(name, Network.TestNet, "obtct", 0x71, 0xd1, 100),
        "obtcregtest" => new(name, Network.RegTest, "obtcrt", 0x72, 0xd2, 110),
        "obtcmainnet" => new(name, Network.Main, "obtc", 0x47, 0x32, 1_002_016),
        _ => throw new ArgumentException($"Unsupported Organic Bitcoin chain '{name}'")
    };

    internal IDestination DecodeAddress(string address)
    {
        if(address.StartsWith(Hrp + "1", StringComparison.OrdinalIgnoreCase))
        {
            var program = Encoders.Bech32(Hrp).Decode(address, out var version);
            return (version, program.Length) switch
            {
                (0, 20) => new WitKeyId(program),
                (0, 32) => new WitScriptId(program),
                (1, 32) => new TaprootPubKey(program),
                _ => throw new FormatException($"Unsupported {Name} witness address")
            };
        }

        var bytes = Encoders.Base58Check.DecodeData(address);
        if(bytes.Length == 21 && bytes[0] == PubKeyPrefix)
            return new KeyId(bytes[1..]);
        if(bytes.Length == 21 && bytes[0] == ScriptPrefix)
            return new ScriptId(bytes[1..]);

        throw new FormatException($"Invalid payout address for {Name}");
    }
}
