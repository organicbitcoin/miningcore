#!/usr/bin/env python3
"""Exercise real Stratum V1, two isolated obtcd nodes and a disposable PostgreSQL cluster."""

import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import secrets
import signal
import socket
import struct
import subprocess
import tempfile
import time
import urllib.error
import urllib.request
from contextlib import contextmanager, ExitStack
from decimal import Decimal

ROOT = Path(__file__).resolve().parents[1]
# Fixture-only P2WSH(OP_TRUE) and P2WPKH addresses. No private keys needed.
ADDRESSES = {
    "obtctestnet": (
        "obtct1qft5p2uhsdcdc3l2ua4ap5qqfg4pjaqlp250x7us7a8qqhrxrxfsqxlmf03",
        "obtct1qfg2rysyhe09kt58durfurntxxlhtc8hzmtsqry",
    ),
    "obtcregtest": (
        "obtcrt1qft5p2uhsdcdc3l2ua4ap5qqfg4pjaqlp250x7us7a8qqhrxrxfsq8t3r08",
        "obtcrt1qfg2rysyhe09kt58durfurntxxlhtc8hzhh4f8x",
    ),
}
PAYOUT_SCRIPT = "00144a14324097cbcb65d0ede0d3c1cd6637eebc1ee2"
HOST = "127.0.0.1"


def ports(n):
    with ExitStack() as stack:
        sockets = [stack.enter_context(socket.socket()) for _ in range(n)]
        for sock in sockets:
            sock.bind((HOST, 0))
        return [s.getsockname()[1] for s in sockets]


def wait_for(check, description, timeout=30):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        try:
            if value := check():
                return value
        except (ConnectionError, urllib.error.URLError):
            pass
        time.sleep(0.1)
    raise RuntimeError(f"Timeout waiting for {description}")


@contextmanager
def process(root, name, args):
    log = root / (name + ".log")
    with log.open("wb") as stream:
        child = subprocess.Popen(args, cwd=root, stdout=stream, stderr=subprocess.STDOUT)
        try:
            yield child
        except BaseException:
            print(log.read_text(errors="replace")[-3500:])
            raise
        finally:
            if child.poll() is None:
                child.send_signal(signal.SIGINT)
                try:
                    child.wait(10)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait()


@contextmanager
def database(root, port):
    password = secrets.token_hex(18)
    password_file = root / "pgpass"
    password_file.write_text(password + "\n")
    data = root / "db"
    subprocess.run(
        [
            "initdb",
            "-D",
            data,
            "-U",
            "miningcore",
            "-A",
            "scram-sha-256",
            "--pwfile",
            password_file,
            "--no-locale",
            "-E",
            "UTF8",
        ],
        check=True,
        stdout=subprocess.DEVNULL,
    )
    with process(
        root,
        "postgres",
        ["postgres", "-D", data, "-h", HOST, "-c", "unix_socket_directories=", "-p", str(port)],
    ):
        wait_for(
            lambda: subprocess.run(
                ["pg_isready", "-h", HOST, "-p", str(port), "-q", "-U", "miningcore", "-d", "postgres"]
            ).returncode
            == 0,
            "local PostgreSQL",
        )

        def sql(*args):
            return subprocess.check_output(
                [
                    "psql",
                    "-XAtq",
                    "-v",
                    "ON_ERROR_STOP=1",
                    "-h",
                    HOST,
                    "-p",
                    str(port),
                    "-U",
                    "miningcore",
                    "-d",
                    "postgres",
                    *args,
                ],
                env={**os.environ, "PGPASSWORD": password},
                text=True,
            ).strip()

        sql("-f", ROOT / "src/Miningcore/Persistence/Postgres/Scripts/createdb.sql")
        yield password, sql


def client(port, password):
    token = base64.b64encode(f"obtc:{password}".encode()).decode()
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def rpc(method, *params):
        payload = json.dumps(dict(id=1, jsonrpc="1.0", method=method, params=params)).encode()
        request = urllib.request.Request(
            f"http://{HOST}:{port}/",
            payload,
            {"Authorization": "Basic " + token, "Content-Type": "application/json"},
        )
        with opener.open(request, timeout=30) as response:
            result = json.load(response, parse_float=Decimal)
        if result.get("error"):
            raise RuntimeError(f"{method}: {result['error']}")
        return result.get("result")

    return rpc


def node(stack, root, name, binary, chain, p2p, port, password, options):
    directory = root / name
    directory.mkdir()
    config = directory / "node.conf"
    config.write_text(f"rpcuser=obtc\nrpcpass={password}\n")
    stack.enter_context(
        process(
            root,
            name,
            [
                binary,
                "--" + chain,
                f"--configfile={config}",
                f"--datadir={directory}/data",
                f"--logdir={directory}/logs",
                f"--listen={HOST}:{p2p}",
                f"--rpclisten={HOST}:{port}",
                "--nodnsseed",
                "--notls",
                "--expiryindex",
                *options,
            ],
        )
    )
    rpc = client(port, password)
    wait_for(lambda: rpc("getblockchaininfo")["chain"] == chain, name)
    return rpc


def sha256d(data):
    return hashlib.sha256(hashlib.sha256(data).digest()).digest()


def spend_witness(rpc):
    # Spend the second mature fixture coinbase, leaving the first for REAP.
    coinbase = rpc("getblock", rpc("getblockhash", 2), 2)["rawtx"][0]
    amount = int(coinbase["vout"][0]["value"] * 100_000_000) - 10000
    tx = (
        bytes.fromhex("02000000000101")
        + bytes.fromhex(coinbase["txid"])[::-1]
        + bytes.fromhex("0000000000ffffffff01")
        + struct.pack("<Q", amount)
        + bytes.fromhex("16" + PAYOUT_SCRIPT + "01015100000000")
    )
    return rpc("sendrawtransaction", tx.hex())


def assemble(job, subscription, extra):
    _, prev, first, last, branch, version, bits, timestamp, _ = job
    _, extra1, size = subscription
    extra2 = extra.to_bytes(size, "little").hex()
    coinbase = bytes.fromhex(first + extra1 + extra2 + last)
    root = sha256d(coinbase)
    for sibling in branch:
        root = sha256d(root + bytes.fromhex(sibling))
    parent = b"".join(bytes.fromhex(prev[i : i + 8])[::-1] for i in range(0, 64, 8))
    header = (
        bytes.fromhex(version)[::-1] + parent + root + struct.pack("<II", int(timestamp, 16), int(bits, 16))
    )
    assert bits == "207fffff" and len(header) == 76
    return header, coinbase, extra2


def check_activation(rpc, job, sub):
    # This fixture has a coinbase only. Recompute the merkle root after
    # each edit so the node checks OEXP itself. No blocks are submitted.
    assert not job[4]
    script = rpc("getblocktemplate")["default_expiry_commitment"]
    assert job[3].count(script) == 1
    for replacement, expected in [
        (script, None),
        ("6a2500000000" + script[12:], "bad-expiry-commitment-missing"),
        (script[:-2] + f"{int(script[-2:], 16) ^ 1:02x}", "bad-expiry-commitment-mismatch"),
    ]:
        candidate = job.copy()
        candidate[3] = job[3].replace(script, replacement)
        header, coinbase, _ = assemble(candidate, sub, 0)
        data = (header + bytes.fromhex("0000000001") + coinbase).hex()
        result = rpc("getblocktemplate", {"mode": "proposal", "data": data})
        assert result == expected, (result, expected)


def solve(job, subscription, extra=0):
    header, _, extra2 = assemble(job, subscription, extra)
    for nonce in range(1000):
        digest = sha256d(header + struct.pack("<I", nonce))
        if int.from_bytes(digest, "little") <= 0x7FFFFF << 232:
            return [job[0], extra2, job[7], f"{nonce:08x}"], digest[::-1].hex()
    raise RuntimeError("No low-difficulty solution found")


def mine(sock, address, count, scenario, rpc):
    stream = sock.makefile("rwb", buffering=0)
    worker = address + ".local"

    def send(i, method, params):
        stream.write((json.dumps(dict(id=i, method=method, params=params)) + "\n").encode())

    send(1, "mining.subscribe", ["obtc-smoke"])
    send(2, "mining.authorize", [worker, "x"])
    sub, job, auth = None, None, False
    while not (sub and job and auth):
        reply = json.loads(stream.readline())
        assert not reply.get("error"), reply
        if reply.get("id") == 1:
            sub = reply["result"]
        elif reply.get("id") == 2:
            auth = reply["result"]
        elif reply.get("method") == "mining.notify":
            job = reply["params"]
    single = scenario == "single"
    for index in range(count):
        if scenario == "activation" and index == 1:
            check_activation(rpc, job, sub)
        params, expected = solve(job, sub)
        if single:
            send(5, "mining.submit", [worker, params[0], "00", *params[2:]])
            assert "Invalid OBTC extra nonce" in str(json.loads(stream.readline()).get("error"))
        send(3, "mining.submit", [worker, *params])
        next_job = None
        accepted = False
        while not accepted or (not single and not next_job):
            reply = json.loads(stream.readline())
            if reply.get("id") == 3:
                assert reply.get("result") is True, reply
                accepted = True
            elif reply.get("method") == "mining.notify" and reply["params"][1] != job[1]:
                next_job = reply["params"]
        if single:
            # Distinct and valid for this parent, so the duplicate-share
            # filter cannot mask a broken one-shot submission guard.
            second, _ = solve(job, sub, extra=1)
            send(4, "mining.submit", [worker, *second])
            while True:
                reply = json.loads(stream.readline())
                if reply.get("id") == 4:
                    assert "single-block limit" in str(reply.get("error")), reply
                    break
        yield expected
        job = next_job


def verify_block(peer, expected, height, activation, template, witness_id):
    block = peer("getblock", expected, 2)
    assert block["height"] == height and block["confirmations"] >= 1
    txs = block["rawtx"]
    assert block["previousblockhash"] == template["previousblockhash"]
    assert [tx["txid"] for tx in txs[1:]] == [tx["txid"] for tx in template["transactions"]]
    if height == 145:
        assert witness_id in [tx["txid"] for tx in txs[1:]]
        assert any(b"REAP:" in bytes.fromhex(tx["hex"]) for tx in txs[1:])
    outputs = txs[0]["vout"]
    assert outputs[0]["scriptPubKey"]["hex"] == PAYOUT_SCRIPT
    assert int(outputs[0]["value"] * 100_000_000) == template["coinbasevalue"]
    scripts = [o["scriptPubKey"]["hex"] for o in outputs if o["value"] == 0]
    required = []
    if height >= activation:
        required.append(template["default_expiry_commitment"])
    if height == 145:
        required.append("6a24aa21a9ed" + template["default_witness_commitment"])
    assert sorted(scripts) == sorted(required)
    print(
        f"height={height} hash={expected} txs={len(txs)} reward={template['coinbasevalue']} sat", flush=True
    )
    return txs[0]["txid"]


def run(root, args):
    p2p, rpc_port, peer_p2p, peer_rpc, stratum, db_port = ports(6)
    password = secrets.token_hex(20)
    mining_address, payout = ADDRESSES[args.chain]
    with ExitStack() as stack:
        db_password, sql = stack.enter_context(database(root, db_port))
        peer = node(
            stack,
            root,
            "observer",
            args.obtcd,
            args.chain,
            peer_p2p,
            peer_rpc,
            password,
            [f"--miningaddr={mining_address}"],
        )
        pool = node(
            stack,
            root,
            "pool",
            args.obtcd,
            args.chain,
            p2p,
            rpc_port,
            password,
            [f"--connect={HOST}:{peer_p2p}", "--nocfilters", "--prune=1536"],
        )
        wait_for(lambda: pool("getconnectioncount") == peer("getconnectioncount") == 1, "peer handshake")
        activation = 100 if args.chain == "obtctestnet" else 110
        start = activation - 2 if args.scenario == "activation" else 144
        count = {"single": 1, "continuous": 7, "activation": 3}[args.scenario]
        tip = peer("generate", start)[-1]
        wait_for(lambda: pool("getbestblockhash") == tip, "pool sync")
        print(args.chain, "synced", tip, flush=True)
        witness_id = spend_witness(pool) if start == 144 else None

        def get_template():
            return pool("getblocktemplate", {"capabilities": ["coinbasevalue"], "rules": ["segwit"]})

        template = get_template()
        assert template["previousblockhash"] == tip
        config = json.loads((ROOT / "examples/organicbitcoin_pool.json").read_text())
        config["logging"]["level"] = "debug"
        config["persistence"]["postgres"].update(port=db_port, password=db_password, database="postgres")
        cfg = config["pools"][0]
        cfg["address"] = payout
        if args.scenario != "single":
            cfg["obtcSingleBlock"] = False
        cfg["ports"] = {str(stratum): cfg["ports"]["3052"]}
        cfg["daemons"][0].update(port=rpc_port, password=password)
        path = root / "miningcore.json"
        path.write_text(json.dumps(config))
        app = stack.enter_context(process(root, "app", ["dotnet", args.dll, "-c", path]))

        def connect():
            if app.poll() is not None:
                raise RuntimeError(f"Pool exited: {app.returncode}")
            return socket.create_connection((HOST, stratum), timeout=10)

        with wait_for(connect, "Stratum listener", 15) as sock:
            records = []
            for expected in mine(sock, payout, count, args.scenario, pool):
                wait_for(
                    lambda: pool("getbestblockhash") == expected == peer("getbestblockhash"),
                    "block propagation",
                    8,
                )
                height = start + len(records) + 1
                coinbase = verify_block(peer, expected, height, activation, template, witness_id)
                records.append(f"{height}|{expected}|{coinbase}")
                template = get_template()
        wait_for(
            lambda: sql(
                "-c",
                "SELECT blockheight,hash,transactionconfirmationdata FROM blocks ORDER BY blockheight",
            ).splitlines()
            == records,
            "persisted blocks",
        )
        assert pool("getblockcount") == peer("getblockcount") == start + count
        assert pool("getexpiryindexstats")["tip_height"] == start + count
        log = (root / "app.log").read_text()
        assert log.count("Submitting block ") == count
        assert log.count("Daemon accepted block ") == count
        assert log.count("OBTC proposal accepted at ") >= count
        assert "OBTC proposal rejected" not in log and " [E] " not in log
        print(f"PASS {args.chain} scenario={args.scenario} blocks={count}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--chain", choices=ADDRESSES, default="obtctestnet")
    parser.add_argument("--scenario", choices=["single", "activation", "continuous"], default="single")
    parser.add_argument("--obtcd", default="obtcd")
    parser.add_argument(
        "--dll", default=ROOT / "src/Miningcore/bin/Release/net6.0/Miningcore.dll", type=Path
    )
    args = parser.parse_args()
    if not __debug__:
        parser.error("checks require Python without -O")
    args.dll = args.dll.resolve()
    if os.sep in args.obtcd:
        args.obtcd = str(Path(args.obtcd).resolve())
    with tempfile.TemporaryDirectory(prefix="obtc-pool-") as directory:
        run(Path(directory), args)
