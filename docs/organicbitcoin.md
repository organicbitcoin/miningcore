# Organic Bitcoin mining

Use coin ID `organicbitcoin` for the SHA-256d chain served by `obtcd`. The
existing `opticalbitcoin` template also uses the ticker OBTC and runs
HeavyHash. Select the coin by ID.

This adapter targets [Miningcore 74.0.1.0 at a553f623](https://github.com/oliverw/miningcore/commit/a553f62301f44c6df80891e408b6526d1dd98692)
and [obtcd at fd81e5fa](https://github.com/organicbitcoin/obtcd/tree/fd81e5fa4d8584f005f44083c5c3bae921e1e79a).
The scope is private Stratum V1 mining, block submission and share recording.
Automated wallet payouts are disabled for the integration test. The tests
below exercise isolated test networks only.

## Build a separate test instance

Use a full Git checkout and a .NET 6 SDK matching the upstream project.
Fetch the upstream version tag if the fork checkout lacks it. GitVersion
derives the displayed assembly version from this tag.

```sh
git clone https://github.com/organicbitcoin/miningcore.git
cd miningcore
if [ ! -f docs/organicbitcoin.md ]; then
  git switch --track origin/feature/obtc-mining
fi
git fetch https://github.com/oliverw/miningcore.git tag v74
dotnet publish src/Miningcore -c Release -p:SkipNativeLibs=true -o ./build/obtc
dotnet test src/Miningcore.Tests -c Release -p:SkipNativeLibs=true \
  --filter 'FullyQualifiedName~ObtcJobTests'
```

The optional `SkipNativeLibs` switch skips unrelated Linux native algorithms.
The SHA-256d path uses managed code. Keep the existing full build for
multi-coin deployments that use native algorithms.

## Reproduce locally without any public peers

Use Python 3.9 or later and run as a non-root user. Put `dotnet`, `initdb`,
`postgres`, `psql` and `pg_isready` on PATH. The test creates a private
PostgreSQL cluster with temporary credentials. It does not use any existing
database, node, wallet or pool configuration. To build the matching node,
run `go build -o /path/to/obtcd .` in the pinned obtcd checkout.

```sh
python3 scripts/obtc-smoke.py --obtcd /path/to/obtcd \
  --dll ./build/obtc/Miningcore.dll --chain obtctestnet --scenario single
```

For all six runs, use the same binaries.

```sh
for chain in obtctestnet obtcregtest; do
  for scenario in single activation continuous; do
    python3 scripts/obtc-smoke.py --obtcd /path/to/obtcd \
      --dll ./build/obtc/Miningcore.dll --chain "$chain" --scenario "$scenario" || exit 1
  done
done
```

Each run starts two fresh loopback nodes with DNS seeding disabled. The
observer bootstraps the chain with `generate`. The pool node uses
`--prune=1536 --nocfilters --expiryindex` without `txindex` or `miningaddr`.
Only the bootstrap uses `generate`. All measured blocks go through
`mining.subscribe`, `mining.authorize`, `mining.notify` and `mining.submit`.
The worker independently derives the block hash from the Stratum job.
The script checks both tips, the observer's block, payout script and amount,
template transaction order, expiry index height, and PostgreSQL block and
coinbase IDs.

| Scenario | Expected behavior |
| --- | --- |
| `single` | Mine height 145 with both REAP and a witness spend. Reject a malformed extra nonce before submission and a second valid solution after the first attempt. |
| `activation` | Mine heights 99–101 on testnet or 109–111 on regtest. At activation the node rejects proposals with a missing or changed expiry commitment. |
| `continuous` | Mine 145–151. Cover a template with no non-coinbase transactions, REAP-only templates and the regtest subsidy change at 150. |

The fixture addresses are disposable. Never use them for a real payout.

## Coordinate one public testnet block

1. Follow the [testnet join guide](https://github.com/organicbitcoin/obtcd/blob/fd81e5fa4d8584f005f44083c5c3bae921e1e79a/docs/testnet-join.md).
   For the pruned configuration, omit `txindex`, keep RPC on loopback,
   and add the three explicit peers.

   ```text
   --obtctestnet --prune=1536 --nocfilters --expiryindex
   --addpeer=seed1.testnet.organicbitcoin.org:19527
   --addpeer=seed2.testnet.organicbitcoin.org:19527
   --addpeer=seed3.testnet.organicbitcoin.org:19527
   ```

2. Check `getblockchaininfo.chain` is `obtctestnet`, confirm live peers,
   compare the same height and block hash with the coordinator, and verify
   the expiry index tip with `getexpiryindexstats`.
3. Copy [the sample](../examples/organicbitcoin_pool.json) outside the
   checkout with owner-only permissions. Set your own testnet payout
   address, database credentials and loopback RPC credentials. The sample
   assumes plain HTTP on a single-user loopback host. Use the existing
   Miningcore database schema or [initialize a dedicated database](../README.md#running-miningcore).
   If using partitioned shares, add the partition for your chosen pool ID.
4. Start only this pool instance using
   `dotnet ./build/obtc/Miningcore.dll -c /path/to/private-config.json`.
   Confirm the detected height and RPC health. At debug level, each template
   that passes proposal validation logs `OBTC proposal accepted at <height>`.
   Leave the worker disconnected until the coordinator pauses other
   producers and confirms the common parent.
5. Connect a single controlled worker on `127.0.0.1:3052` with username
   `<your-OBTC-testnet-address>.worker`. Testnet has extremely low difficulty.
   Stop the worker immediately after the first submission attempt, including
   a rejection or timeout. Keep the hash and any rejection reason. Verify
   `getblockhash <height>` on independent nodes before resuming production.

The example enables `obtcSingleBlock`. This limits one **pool instance**
to one `submitblock` attempt across all its workers, even when the response
is lost. A process restart resets the limit. Disable automatic restarts and
run only one such instance during the test. The default for an omitted
setting is continuous mining. Never copy the test port difficulty to a
production pool.

## Wire behavior and diagnostics

| Chain | Bech32 / Bech32m HRP | P2PKH / P2SH | First mandatory expiry commitment |
| --- | --- | --- | ---: |
| `obtctestnet` | `obtct` | `71` / `d1` | 100 |
| `obtcregtest` | `obtcrt` | `72` / `d2` | 110 |
| `obtcmainnet` candidate | `obtc` | `47` / `32` | 1,002,016 |

The two Base58 prefixes are hexadecimal. The node validates the address
against its chain. The pool supports P2PKH, P2SH, P2WPKH, P2WSH and P2TR.
Mainnet parameters are provisional. This adapter does not target the
private 72-hour rehearsal chain. Recheck
[network parameters](https://github.com/organicbitcoin/obtcd/blob/fd81e5fa4d8584f005f44083c5c3bae921e1e79a/chaincfg/params_obtc.go)
before switching node revisions.

- The manager uses `getinfo` for peer counts. It requests
  `getblocktemplate` with `coinbasevalue` and keeps the node's transaction
  list intact, including REAP. The value already includes its fee.
- Each required `default_expiry_commitment` is the complete 39-byte OEXP v1
  script for one zero-value output. Missing or malformed data stops the
  job. Check the node revision and refresh the template if the tip moved.
- Witness data has a separate zero-value output. The pinned node returns
  a 32-byte digest. The adapter also accepts a complete 38-byte witness
  script. Stratum receives a stripped coinbase for txid calculation.
  The submitted block includes the witness reserved value when required.
- Before advertising work, the pool tests a serialized candidate with
  placeholder extra nonce and nonce via `getblocktemplate` proposal mode.
  A non-null result or RPC error prevents distribution. After a solved
  block, `submitblock` and `getblock` run sequentially. The pool requires
  a matching hash and height, a coinbase ID and positive confirmations before
  recording a block. A queued orphan alone cannot pass.

See the [miner operator notes](https://github.com/organicbitcoin/obtcd/blob/fd81e5fa4d8584f005f44083c5c3bae921e1e79a/MINER_OPERATOR_REAP_NOTES.md#building-a-custom-coinbase)
for the node's commitment and REAP rules.
