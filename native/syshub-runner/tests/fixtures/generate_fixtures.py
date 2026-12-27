"""Write the four Sysinternals fixtures next to this script. The data is invented.

Only the names of processes that ship with Windows are real.

Run it with Python 3.10 or later from any directory:

    python native/syshub-runner/tests/fixtures/generate_fixtures.py

The output is the same on every run. `git diff --exit-code` afterwards proves that the committed
files are current. The parser tests and the `micro_hotpath` bench assert values from these tables.
"""

import random
from dataclasses import dataclass
from pathlib import Path
from typing import NamedTuple

SEED = 407249
HOST = "CONTOSO-LAB"
LOGICAL_CORES = 12
MEMORY_MB = 32_468
# 2 days 13 hours 27 minutes 41 seconds before the `pslist` snapshot.
UPTIME_MS = 221_261_350


class Image(NamedTuple):
    """One kind of process. `parent` is a `key`, or None when the parent has exited."""

    key: str
    parent: str | None
    copies: int
    priority: int
    threads: int
    handles: int
    private_kb: int
    cpu_ms: int
    delay_ms: int
    virtual_kb: int | None = None
    working_set_kb: int | None = None

    @property
    def name(self) -> str:
        """Two entries can share an image name: `margie#worker` prints as `margie`."""
        return self.key.partition("#")[0]


MINUTE = 60_000
HOUR = 60 * MINUTE

# An entry with one copy is printed as written. More copies vary around the written values.
# `Secure System` and `Registry` started before the boot clock was set, as on real machines.
BOOT = [
    Image("Idle", None, 1, 0, 12, 0, 60, 0, 0, 8, 8),
    Image("System", "Idle", 1, 8, 316, 6204, 212, 1_934_265, 0, 9_304, 7_148),
    Image("Secure System", None, 1, 8, 0, 0, 196, 0, -2_140, 3_120, 81_204),
    Image("Registry", None, 1, 8, 4, 0, 9_416, 2_515, -2_128, 164_380, 62_772),
    Image("smss", "System", 1, 11, 2, 61, 1_208, 140, 9),
    Image("csrss", None, 1, 13, 14, 702, 2_416, 4_031, 4_870),
    Image("wininit", None, 1, 13, 1, 168, 1_580, 93, 5_330),
    Image("csrss#console", None, 1, 13, 17, 934, 3_944, 96_718, 5_345),
    Image("services", "wininit", 1, 9, 9, 822, 7_604, 61_390, 90),
    Image("LsaIso", "wininit", 1, 8, 1, 43, 1_364, 15, 110),
    Image("lsass", "wininit", 1, 9, 11, 1_986, 13_872, 88_203, 118),
    Image("winlogon", None, 1, 13, 5, 284, 3_052, 531, 5_410),
    Image("fontdrvhost", "wininit", 1, 8, 5, 37, 1_912, 62, 320),
    Image("fontdrvhost#console", "winlogon", 1, 8, 5, 37, 6_180, 1_375, 260),
    Image("dwm", "winlogon", 1, 13, 21, 1_655, 214_908, 2_804_671, 700),
    Image("Memory Compression", "System", 1, 8, 58, 0, 5_332, 402_187, 7_900, 2_841_600, 1_046_212),
    Image("svchost", "services", 71, 8, 7, 260, 4_300, 21_000, 22_000),
    Image("spoolsv", "services", 1, 8, 10, 461, 7_236, 1_890, 9_400),
    Image("MpDefenderCoreService", "services", 1, 8, 12, 488, 18_540, 46_250, 9_900),
    Image("MsMpEng", "services", 1, 8, 38, 1_140, 402_616, 5_310_442, 10_050),
    Image("contoso-sync-host", "services", 2, 8, 14, 420, 38_000, 310_000, 12_000),
    Image("contoso-sync.agent", "contoso-sync-host", 2, 6, 6, 180, 11_000, 15_000, 3_000),
    Image("fabrikam_update_service", "services", 1, 8, 4, 219, 6_028, 704, 12_800),
    Image("northwind-db", "services", 1, 8, 64, 2_310, 2_406_112, 3_904_110, 13_300),
    Image("northwind-db#worker", "northwind-db", 6, 8, 9, 240, 64_000, 420_000, 5_000),
    Image("litware-indexer", "services", 1, 4, 27, 12_480, 188_324, 1_260_905, 14_100),
    Image("woodgrove-printer", "services", 1, 8, 3, 152, 2_940, 0, 14_700),
    Image("proseware.license.v4", "services", 1, 8, 8, 301, 21_468, 9_120, 15_200),
    Image("lucerne-audio", "services", 1, 24, 6, 344, 14_212, 702_334, 15_900),
    Image("trey_metrics", "services", 1, 6, 11, 275, 26_788, 199_406, 16_400),
    Image("SearchIndexer", "services", 1, 8, 24, 973, 61_044, 288_015, 120_000),
    Image("NisSrv", "services", 1, 8, 4, 246, 4_812, 2_703, 95_000),
    Image("SecurityHealthService", "services", 1, 8, 5, 388, 5_520, 1_015, 140_000),
    Image("tailspin-vpn", "services", 2, 8, 5, 210, 8_200, 6_000, 17_000),
    Image("WUDFHost", "services", 3, 8, 6, 230, 2_600, 900, 18_000),
    Image("dasHost", "svchost", 1, 8, 4, 266, 4_336, 1_203, 21_000),
    Image("audiodg", "svchost", 1, 8, 7, 233, 13_964, 640_118, 46_000),
    Image("WmiPrvSE", "svchost", 3, 8, 9, 240, 9_800, 45_000, 30_000),
]

SESSION = [
    Image("sihost", "svchost", 1, 8, 12, 744, 8_852, 14_812, 70_000),
    Image("taskhostw", "svchost", 3, 8, 8, 320, 7_200, 6_200, 72_000),
    Image("ctfmon", "svchost", 1, 13, 10, 517, 6_904, 38_421, 74_000),
    Image("explorer", None, 1, 8, 92, 4_377, 246_540, 1_702_968, 98_000),
    Image("StartMenuExperienceHost", "svchost", 1, 8, 9, 802, 41_216, 7_515, 104_000),
    Image("ShellExperienceHost", "svchost", 1, 8, 11, 640, 28_772, 3_046, 105_000),
    Image("SearchHost", "svchost", 1, 8, 46, 1_734, 156_380, 26_906, 104_500),
    Image("TextInputHost", "svchost", 1, 8, 13, 596, 34_520, 11_984, 109_000),
    Image("RuntimeBroker", "svchost", 13, 8, 4, 290, 6_100, 2_300, 9 * HOUR),
    Image("dllhost", "svchost", 4, 8, 5, 190, 3_900, 700, 5 * HOUR),
    Image("ApplicationFrameHost", "svchost", 1, 8, 5, 431, 14_612, 5_218, 26 * HOUR),
    Image("SystemSettings", "svchost", 1, 8, 19, 988, 52_104, 2_140, 31 * HOUR),
    Image("smartscreen", "svchost", 1, 8, 7, 392, 9_948, 484, 60 * HOUR),
]

APPS = [
    Image("contoso-sync", "explorer", 1, 8, 29, 1_122, 98_304, 121_640, 14_000),
    Image("contoso-sync#helper", "contoso-sync", 3, 6, 6, 170, 9_000, 1_500, 60_000),
    Image("alpine-notes", "explorer", 1, 8, 18, 640, 71_020, 40_312, 3 * HOUR),
    Image("Litware Mail", "explorer", 1, 8, 41, 1_538, 224_696, 310_775, 4 * HOUR),
    Image("Northwind Trader (x64)", "explorer", 1, 8, 33, 911, 143_088, 95_046, 28 * HOUR),
    Image("wingtip-player", "explorer", 1, 10, 26, 702, 88_452, 806_550, 51 * HOUR),
    Image("tailspin-launcher", "explorer", 1, 8, 0, 0, 92, 31, 40 * HOUR),
    Image("graphic-design-inst.preview-x64", "explorer", 1, 8, 15, 487, 66_236, 7_406, 55 * HOUR),
    Image("tailspin", "explorer", 1, 8, 58, 3_406, 1_284_512, 4_218_007, 2 * HOUR),
    Image("tailspin#crash", "tailspin", 1, 8, 7, 148, 2_104, 0, 80),
    Image("tailspin#gpu", "tailspin", 1, 10, 24, 1_208, 318_944, 1_904_332, 400),
    Image("tailspin#utility", "tailspin", 6, 8, 11, 310, 22_000, 90_000, 2_000),
    Image("tailspin#tab", "tailspin", 31, 4, 17, 330, 96_000, 130_000, 50 * HOUR),
    Image("Fabrikam Editor (Preview)", "explorer", 1, 8, 37, 1_402, 176_208, 903_144, 5 * HOUR),
    Image("Fabrikam Editor (Preview)#gpu", "Fabrikam Editor (Preview)", 1, 10, 19, 812, 204_416, 1_100_236, 300),
    Image("Fabrikam Editor (Preview)#window", "Fabrikam Editor (Preview)", 9, 8, 16, 340, 142_000, 260_000, 40 * HOUR),
    Image("fabrikam-language-server", "Fabrikam Editor (Preview)#window", 1, 8, 22, 366, 1_102_336, 1_530_904, 9_000),
    Image("fabrikam-language-server#worker", "fabrikam-language-server", 5, 8, 9, 200, 58_000, 88_000, 40_000),
    Image("contoso-terminal", "explorer", 1, 8, 31, 1_016, 84_516, 266_480, 6 * HOUR),
    Image("conhost#terminal", "contoso-terminal", 9, 8, 5, 130, 6_800, 9_000, 45 * HOUR),
    Image("cmd", "contoso-terminal", 9, 8, 1, 68, 4_400, 60, 45 * HOUR),
    Image("cmd#task", "Fabrikam Editor (Preview)#window", 8, 8, 1, 68, 4_300, 0, 15 * HOUR),
    Image("conhost#task", "cmd#task", 8, 8, 3, 110, 5_600, 90, 12),
]

# A build started from the terminal, for the deep end of the tree.
BUILD = [
    Image("woodgrove-agent", "cmd", 10, 8, 13, 260, 74_000, 110_000, 9 * HOUR),
    Image("woodgrove-agent#session", "woodgrove-agent", 14, 8, 11, 240, 52_000, 36_000, 5 * MINUTE),
    Image("adventure-works", "woodgrove-agent#session", 22, 8, 8, 190, 27_000, 8_000, 4 * MINUTE),
    Image("conhost#build", "adventure-works", 18, 8, 3, 110, 5_500, 60, 15),
    Image("litware-run", "adventure-works", 24, 8, 6, 150, 12_000, 3_000, 2 * MINUTE),
    Image("litware-run#shard", "litware-run", 24, 8, 5, 140, 9_000, 1_400, MINUTE),
    Image("proseware_test-runner", "litware-run#shard", 21, 8, 4, 120, 7_600, 400, 30_000),
    Image("margie", "proseware_test-runner", 20, 8, 3, 95, 3_100, 0, 5_000),
]

# `pslist` and `pslist -t` run one after the other, so each sees a short-lived pair the other misses.
PROBE_PARENT = "contoso-terminal"
PROBES = [
    Image("contoso-shell", PROBE_PARENT, 1, 8, 1, 74, 4_212, 15, 0),
    Image("contoso-probe", "contoso-shell", 1, 8, 2, 133, 2_068, 0, 62),
]
# The address space that an image reserves. Most 64-bit images reserve 2 TB.
RESERVED_KB = [2**31, 2**31, 2**31, 2**31, 4_194_304, 4_194_304, 67_108_864]


@dataclass
class Process:
    image: Image
    parent: "Process | None"
    started_ms: int
    threads: int
    handles: int
    private_kb: int
    cpu_ms: int
    virtual_kb: int
    working_set_kb: int
    pid: int = 0


class Dice:
    """Only `Random.random()` is stable across Python versions, so all draws go through it."""

    def __init__(self, seed: int):
        self._random = random.Random(seed).random

    def between(self, low: int, high: int) -> int:
        return low + int(self._random() * (high - low + 1))

    def around(self, value: int, percent: int) -> int:
        return max(min(value, 1), value * self.between(100 - percent, 100 + percent) // 100)

    def pick(self, options: list):
        return options[self.between(0, len(options) - 1)]


def spawn(image: Image, parent: Process | None, started_ms: int, dice: Dice) -> Process:
    def vary(value: int, percent: int) -> int:
        return dice.around(value, percent) if image.copies > 1 else value

    private_kb = vary(image.private_kb, 70)
    return Process(
        image=image,
        parent=parent,
        started_ms=started_ms,
        threads=vary(image.threads, 60),
        handles=vary(image.handles, 60),
        private_kb=private_kb,
        cpu_ms=vary(image.cpu_ms, 95),
        virtual_kb=image.virtual_kb or dice.pick(RESERVED_KB) + private_kb + dice.between(9_000, 90_000),
        working_set_kb=image.working_set_kb or private_kb * dice.between(90, 210) // 100 + 2_048,
    )


def start_time(image: Image, parent: Process | None, dice: Dice) -> int:
    parent_ms = parent.started_ms if parent else 0
    if image.copies == 1:
        return parent_ms + image.delay_ms
    delay_ms = dice.around(image.delay_ms, 90) + dice.between(0, 999)
    return parent_ms + min(delay_ms, (UPTIME_MS - parent_ms) * 9 // 10)


def spawn_all(dice: Dice) -> list[Process]:
    by_key: dict[str | None, list] = {None: [None]}
    for image in [*BOOT, *SESSION, *APPS, *BUILD]:
        by_key[image.key] = []
        for _ in range(image.copies):
            parent = dice.pick(by_key[image.parent])
            by_key[image.key].append(spawn(image, parent, start_time(image, parent, dice), dice))
    del by_key[None]
    processes = [p for group in by_key.values() for p in group]
    # `pslist` lists processes from oldest to newest, after `Idle` and `System`.
    processes.sort(key=lambda p: (p.image.key not in ("Idle", "System"), p.started_ms))
    processes[0].cpu_ms = LOGICAL_CORES * UPTIME_MS - sum(p.cpu_ms for p in processes)
    return processes


def assign_pids(processes: list[Process], dice: Dice) -> None:
    """PIDs are multiples of four. They rise during boot and are reused in any order later."""
    used = {0}
    boot_pid = 4
    for process in processes[1:]:
        if process.started_ms < MINUTE:
            process.pid = boot_pid
            boot_pid += 4 * dice.between(6, 28)
        else:
            while process.pid in used:
                process.pid = 4 * dice.between(2_100, 9_900)
        used.add(process.pid)


def spawn_probes(processes: list[Process], pids: list[int], started_ms: int, dice: Dice) -> list[Process]:
    parent = next(p for p in processes if p.image.key == PROBE_PARENT)
    probes = []
    for image, pid in zip(PROBES, pids, strict=True):
        started_ms += image.delay_ms
        parent = spawn(image, parent, started_ms, dice)
        parent.pid = pid
        probes.append(parent)
    return probes


def clock(ms: int) -> str:
    seconds = ms // 1000
    return f"{seconds // 3600}:{seconds // 60 % 60:02}:{seconds % 60:02}.{ms % 1000:03}"


def render_stats(processes: list[Process]) -> str:
    lines = [
        f"Process information for {HOST}:",
        "",
        "Name                Pid Pri Thd  Hnd   Priv        CPU Time    Elapsed Time",
    ]
    for p in processes:
        lines.append(
            f"{p.image.name:<17} {p.pid:>5} {p.image.priority:>3} {p.threads:>3} {p.handles:>4}"
            f" {p.private_kb:>6} {clock(p.cpu_ms):>15} {clock(UPTIME_MS - p.started_ms):>15}"
        )
    return "\n".join(lines) + "\n"


def render_tree(processes: list[Process]) -> str:
    lines = [
        f"Process information for {HOST}:",
        "",
        "Name                             Pid Pri Thd  Hnd      VM      WS    Priv",
    ]
    children: dict[int | None, list[Process]] = {}
    for p in sorted(processes, key=lambda p: p.pid):
        children.setdefault(p.parent.pid if p.parent else None, []).append(p)

    def visit(p: Process, depth: int) -> None:
        lines.append(
            f"{'  ' * depth + p.image.name:<30} {p.pid:>5} {p.image.priority:>3} {p.threads:>3} {p.handles:>4}"
            f" {p.virtual_kb:>7} {p.working_set_kb:>7} {p.private_kb:>7}"
        )
        for child in children.get(p.pid, []):
            visit(child, depth + 1)

    for root in children[None]:
        visit(root, 0)
    return "\n".join(lines) + "\n"


def drift(processes: list[Process], dice: Dice) -> None:
    """A few counters move between the two `pslist` runs."""
    for p in processes[1:]:
        if p.image.copies > 1 and dice.between(1, 10) == 1:
            p.handles += dice.between(1, 6)
            p.private_kb += 4 * dice.between(1, 200)


class Endpoint(NamedTuple):
    """Lines that `tcpvcon` prints for one image. `-n -c` leaves out ports, so equal lines repeat."""

    protocol: str
    image: str
    processes: int
    state: str
    local: str
    remotes: list[str]
    repeats: int = 1


ANY4, ANY6 = "0.0.0.0", "[0:0:0:0:0:0:0:0]"
LOOPBACK4, LOOPBACK6 = "127.0.0.1", "[0:0:0:0:0:0:0:1]"
LAN4, LAN6 = "192.0.2.24", "[2001:db8:0:0:0:0:0:24]"
SWITCH4 = "198.51.100.1"


def web(first: int, count: int) -> list[str]:
    return [f"203.0.113.{host}" for host in range(first, first + count)]


ENDPOINTS = [
    Endpoint("TCP", "svchost", 7, "LISTENING", ANY4, [ANY4]),
    Endpoint("TCP", "System", 1, "LISTENING", LAN4, [ANY4]),
    Endpoint("TCP", "System", 1, "LISTENING", SWITCH4, [ANY4]),
    Endpoint("TCP", "System", 1, "LISTENING", ANY4, [ANY4], 3),
    Endpoint("TCP", "wininit", 1, "LISTENING", ANY4, [ANY4]),
    Endpoint("TCP", "services", 1, "LISTENING", ANY4, [ANY4]),
    Endpoint("TCP", "lsass", 1, "LISTENING", ANY4, [ANY4]),
    Endpoint("TCP", "spoolsv", 1, "LISTENING", ANY4, [ANY4]),
    Endpoint("TCP", "northwind-db", 1, "LISTENING", LOOPBACK4, [ANY4], 2),
    Endpoint("TCP", "Fabrikam Editor (Preview)", 1, "LISTENING", LOOPBACK4, [ANY4], 4),
    Endpoint("TCP", "fabrikam-language-server", 1, "LISTENING", LOOPBACK4, [ANY4]),
    Endpoint("TCP", "contoso-sync-host", 2, "LISTENING", LOOPBACK4, [ANY4]),
    Endpoint("TCP", "proseware.license.v4", 1, "LISTENING", LOOPBACK4, [ANY4]),
    Endpoint("TCP", "lucerne-audio", 1, "LISTENING", ANY4, [ANY4]),
    Endpoint("TCP", "adventure-works", 5, "LISTENING", LOOPBACK4, [ANY4], 2),
    Endpoint("TCP", "northwind-db", 1, "ESTABLISHED", LOOPBACK4, [LOOPBACK4], 8),
    Endpoint("TCP", "northwind-db#worker", 6, "ESTABLISHED", LOOPBACK4, [LOOPBACK4], 2),
    Endpoint("TCP", "Fabrikam Editor (Preview)", 1, "ESTABLISHED", LOOPBACK4, [LOOPBACK4], 5),
    Endpoint("TCP", "fabrikam-language-server", 1, "ESTABLISHED", LOOPBACK4, [LOOPBACK4], 2),
    Endpoint("TCP", "contoso-sync", 1, "ESTABLISHED", LAN4, web(4, 5)),
    Endpoint("TCP", "SearchHost", 1, "ESTABLISHED", LAN4, web(64, 3)),
    Endpoint("TCP", "MsMpEng", 1, "ESTABLISHED", LAN4, web(68, 2)),
    Endpoint("TCP", "wingtip-player", 1, "ESTABLISHED", LAN4, web(71, 3), 2),
    Endpoint("TCP", "alpine-notes", 1, "ESTABLISHED", LAN4, web(75, 2)),
    Endpoint("TCP", "fabrikam_update_service", 1, "ESTABLISHED", LAN4, web(78, 1)),
    Endpoint("TCP", "trey_metrics", 1, "ESTABLISHED", LAN4, web(82, 2), 2),
    Endpoint("TCP", "Litware Mail", 1, "ESTABLISHED", LAN4, web(11, 3), 2),
    Endpoint("TCP", "Northwind Trader (x64)", 1, "ESTABLISHED", LAN4, web(16, 2)),
    Endpoint("TCP", "tailspin#utility", 1, "ESTABLISHED", LAN4, web(20, 14)),
    Endpoint("TCP", "svchost", 2, "ESTABLISHED", LAN4, web(40, 1)),
    Endpoint("TCP", "tailspin-vpn", 1, "ESTABLISHED", LAN4, ["198.51.100.77"]),
    Endpoint("TCP", "tailspin#utility", 1, "CLOSE_WAIT", LAN4, web(41, 4)),
    Endpoint("TCP", "Litware Mail", 1, "CLOSE_WAIT", LAN4, web(12, 1), 3),
    Endpoint("TCP", "contoso-sync-host", 2, "CLOSE_WAIT", LAN4, web(47, 1)),
    Endpoint("TCP", "fabrikam_update_service", 1, "CLOSE_WAIT", LAN4, web(79, 1), 2),
    Endpoint("TCP", "[System Process]", 1, "TIME_WAIT", LOOPBACK4, [LOOPBACK4], 15),
    Endpoint("TCP", "[System Process]", 1, "TIME_WAIT", LAN4, web(50, 9)),
    Endpoint("TCP", "[System Process]", 1, "TIME_WAIT", LAN4, web(60, 2), 3),
    Endpoint("UDP", "svchost", 8, "*", ANY4, ["*"], 2),
    Endpoint("UDP", "System", 1, "*", LAN4, ["*"], 2),
    Endpoint("UDP", "System", 1, "*", SWITCH4, ["*"], 2),
    Endpoint("UDP", "svchost", 1, "*", LAN4, ["*"], 3),
    Endpoint("UDP", "svchost", 1, "*", LOOPBACK4, ["*"], 2),
    Endpoint("UDP", "dasHost", 1, "*", ANY4, ["*"], 4),
    Endpoint("UDP", "contoso-sync", 1, "*", ANY4, ["*"]),
    Endpoint("UDP", "tailspin#utility", 1, "*", ANY4, ["*"], 8),
    Endpoint("UDP", "wingtip-player", 1, "*", ANY4, ["*"], 3),
    Endpoint("UDP", "lucerne-audio", 1, "*", ANY4, ["*"], 2),
    Endpoint("UDP", "lucerne-audio", 1, "*", LAN4, ["*"]),
    Endpoint("UDP", "Litware Mail", 1, "*", LOOPBACK4, ["*"]),
    Endpoint("UDP", "SearchHost", 1, "*", ANY4, ["*"]),
    Endpoint("UDP", "tailspin-vpn", 2, "*", LAN4, ["*"]),
    Endpoint("TCPV6", "svchost", 7, "LISTENING", ANY6, [ANY6]),
    Endpoint("TCPV6", "System", 1, "LISTENING", ANY6, [ANY6], 3),
    Endpoint("TCPV6", "wininit", 1, "LISTENING", ANY6, [ANY6]),
    Endpoint("TCPV6", "services", 1, "LISTENING", ANY6, [ANY6]),
    Endpoint("TCPV6", "lsass", 1, "LISTENING", ANY6, [ANY6]),
    Endpoint("TCPV6", "spoolsv", 1, "LISTENING", ANY6, [ANY6]),
    Endpoint("TCPV6", "northwind-db", 1, "LISTENING", LOOPBACK6, [ANY6]),
    Endpoint("TCPV6", "northwind-db", 1, "ESTABLISHED", LOOPBACK6, [LOOPBACK6], 2),
    Endpoint("TCPV6", "contoso-sync", 1, "ESTABLISHED", LAN6, ["[2001:db8:0:53:0:0:0:11]"]),
    Endpoint("TCPV6", "tailspin#utility", 1, "ESTABLISHED", LAN6, ["[2001:db8:0:51:0:0:0:8]"]),
    Endpoint("TCPV6", "tailspin#utility", 1, "ESTABLISHED", LAN6, ["[2001:db8:0:52:0:0:0:3]"]),
    Endpoint("UDPV6", "svchost", 7, "*", ANY6, ["*"], 2),
    Endpoint("UDPV6", "svchost", 1, "*", LOOPBACK6, ["*"], 2),
    Endpoint("UDPV6", "svchost", 1, "*", LAN6, ["*"], 3),
    Endpoint("UDPV6", "dasHost", 1, "*", ANY6, ["*"], 4),
    Endpoint("UDPV6", "wingtip-player", 1, "*", ANY6, ["*"], 2),
    Endpoint("UDPV6", "tailspin#utility", 1, "*", ANY6, ["*"], 3),
]


def render_tcpvcon(processes: list[Process]) -> str:
    pids: dict[str, list[int]] = {"[System Process]": [0]}
    for p in processes:
        pids.setdefault(p.image.key, []).append(p.pid)

    lines = []
    for protocol in ("TCP", "UDP", "TCPV6", "UDPV6"):
        pending = [
            (f"{protocol},{image_file(e.image)},{pid},{e.state},{e.local},{remote}", e.repeats)
            for e in ENDPOINTS
            if e.protocol == protocol
            for pid in pids[e.image][: e.processes]
            for remote in e.remotes
        ]
        # Equal lines land in different passes. Only the last passes put them next to each other.
        for turn in range(max(repeats for _, repeats in pending)):
            lines += [line for line, repeats in pending if repeats > turn]
    return "\n".join(lines) + "\n"


def image_file(key: str) -> str:
    name = key.partition("#")[0]
    return name if name in ("System", "[System Process]") else f"{name}.exe"


def render_psinfo() -> str:
    seconds = UPTIME_MS // 1000
    uptime = (
        f"{seconds // 86400} days {seconds // 3600 % 24} hours"
        f" {seconds // 60 % 60} minutes {seconds % 60} seconds"
    )
    fields = [
        ("Uptime", uptime),
        ("Kernel version", "Windows 10 Pro, Multiprocessor Free"),
        ("Product type", "Professional"),
        ("Product version", "6.3"),
        ("Service pack", "0"),
        ("Kernel build number", "19045"),
        ("Registered organization", ""),
        ("Registered owner", "Contoso User"),
        ("IE version", "9.0000"),
        ("System root", r"C:\Windows"),
        ("Processors", str(LOGICAL_CORES)),
        ("Processor speed", "3.0 GHz"),
        # The CPU pads its brand string to 47 characters.
        ("Processor type", f"{'Contoso C9 1200X 12-Core Processor':<47}"),
        ("Physical memory", f"{MEMORY_MB} MB"),
        ("Video driver", "Fabrikam Graphics GX 500"),
    ]
    lines = [rf"System information for \\{HOST}:"]
    lines += [f"{label + ':':<27}{value}" for label, value in fields]
    return "\r\n".join(lines) + "\r\n"


def build_fixtures() -> dict[str, bytes]:
    dice = Dice(SEED)
    processes = spawn_all(dice)
    assign_pids(processes, dice)
    stats = render_stats(processes + spawn_probes(processes, [40_004, 40_016], UPTIME_MS - 141, dice))
    tcpvcon = render_tcpvcon(processes)
    drift(processes, dice)
    tree = render_tree(processes + spawn_probes(processes, [40_024, 40_032], UPTIME_MS, dice))
    return {
        "pslist.bin": stats.encode("ascii"),
        "pslist_tree.bin": tree.encode("ascii"),
        "tcpvcon.bin": tcpvcon.encode("ascii"),
        "psinfo_utf16.bin": render_psinfo().encode("utf-16-le"),
    }


if __name__ == "__main__":
    for file_name, content in build_fixtures().items():
        (Path(__file__).parent / file_name).write_bytes(content)
        print(f"{file_name}: {len(content)} bytes")
