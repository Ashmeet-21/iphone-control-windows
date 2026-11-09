"""Shows the iPhone's screen and sends real touches and keys over USB or Wi-Fi, using Apple's developer
services. No AirPlay, AssistiveTouch or Bluetooth. The app talks to this process over stdin and reads
frames from shared memory. Nothing typed, touched or shown is ever logged or saved.

Receiving the stream follows DanielLemky/omarchy-iphone-mirror (MIT), which reuses pymobiledevice3's receiver.

    m x y      move (0-65535), drags if the finger is down
    d / u      finger down / up at the last position
    w n        scroll n notches at the last position
    k mods a,b keys held: modifier bits, then keyboard usages
    p usage    hold a system button (0 lets go)
    s usage    tap a system button
    z w h      size of the laptop window, in pixels
    a 1 / a 0  play the phone's sound on the laptop, or stop
    r left     turn the screen a quarter turn (left or right), even with rotation lock on
    o bundle   open an app
    x path     save the current picture at full size
    q          let go of everything and exit
"""
import array
import asyncio
import base64
import contextlib
import ctypes
import logging
import mmap
import os
import queue
import re
import shutil
import socket
import struct
import subprocess
import sys
import threading
import inspect
import time
import unicodedata
import uuid

import av
import ifaddr
from PIL import Image

from pymobiledevice3 import bonjour
from pymobiledevice3.remote import userspace_tunnel as ut
from pymobiledevice3.remote.core_device import vnc_server
from pymobiledevice3.remote.core_device.app_service import AppServiceService
from pymobiledevice3.remote.core_device.display_service import DisplayService
from pymobiledevice3.remote.core_device.hevc_av import parse_sps, remove_emulation_prevention
from pymobiledevice3.remote.core_device.orientation_service import OrientationService
from pymobiledevice3.remote.core_device.hid_service import (
    HID_BUTTON_STATE_DOWN, HID_BUTTON_STATE_UP, TOUCHSCREEN_STATE_CONTACT, TOUCHSCREEN_STATE_RELEASE,
    IndigoHIDService, UniversalHIDServiceService,
)
from pymobiledevice3.remote.core_device.screen_stream import open_media_receiver
from pymobiledevice3.remote.core_device.vnc_server import VncStreamServer
from pymobiledevice3.services.afc import AfcService
from pymobiledevice3.services.house_arrest import HouseArrestService
from pymobiledevice3.services.installation_proxy import InstallationProxyService
from pymobiledevice3.services.springboard import SpringBoardServicesService
from pymobiledevice3.remote.tunnel_service import (
    create_core_device_tunnel_service_using_remotepairing, get_remote_pairing_tunnel_services,
    iter_remote_pair_records_by_identifier,
)
from pymobiledevice3.usbmux import list_devices
from pymobiledevice3.exceptions import ConnectionTerminatedError, PyMobileDevice3Exception

CONSUMER_PAGE = 0x0C
HOME_KEY, HOME_BUTTON = 0x0B, 0x40
WHEEL_STEP = 7000      # one notch is about 10% of the screen
HOLD_REFRESH = 0.1     # seconds between repeats while the finger rests
PUMP_INTERVAL = 0.008  # about 120 touch samples a second, the phone's own touch rate
SCROLL_EASE = 0.28     # each step covers this share of the remaining scroll
SCROLL_IDLE = 0.09     # lift the finger this long after the last notch
SCROLL_START = 6000     # a scroll never starts this close to an edge, where iOS keeps its own gestures
SCROLL_REGRAB = 14400   # a long scroll picks up again this far in (22%), clear of floating tab and search bars
SCROLL_EDGE = 1500     # keep the scrolling finger just inside the screen
BOTTOM_ZONE = 2390     # bottom 34 points, the strip iOS keeps for the home bar
BAR_RISE = 2800        # dragging the bar up about 40 points counts as lifting it
BAR_HOLD = 0.25        # pausing this long after lifting the bar opens the app cards
BAR_STILL = 200        # movement smaller than this counts as a pause
FLING_GAP = 0.15       # notches closer together than this are a flick, not careful scrolling
FLING_STEP = 840       # lowest speed during a flick, per touch sample: about 1500 points a second
FLING_SPEED = 35000    # about 500 points a second: faster than this and the finger lifts while moving
SCROLL_LIFT_AFTER = 0.05   # seconds without input before a fast scroll counts as finished
LIFT_SAMPLES = 3       # touch samples sent at speed before the finger lifts
PHOTO_TYPES = {".heic", ".heif", ".jpg", ".jpeg", ".png", ".gif", ".dng", ".webp", ".tif", ".tiff", ".mov", ".mp4", ".m4v"}
READ_SIZE = 1024 * 1024
HOME_GAP = 0.6         # slower than a double press, which would open the App Switcher
NO_VIDEO_LIMIT = 8     # even a still screen keeps sending, so silence means the stream has died
WIFI_SILENCE_LIMIT = 15   # Wi-Fi can pause for a few seconds without the link being gone
WIFI_ADDRESS_FILE = os.path.join(os.environ.get("APPDATA", "."), "iPhoneControl", "wifi-address.txt")
MAX_W, MAX_H = 1296, 2816
HEADER = 16            # sequence, width, height, reserved
SHARED_NAME = "iPhoneControlVideo"
ICON_DIR = os.path.join(os.environ.get("APPDATA", "."), "iPhoneControl", "icons")
NOT_APPS = {"com.apple.webapp", "com.apple.FTMInternal"}   # listed by iOS but not openable as apps
SAFE_BUNDLE = re.compile(r"[A-Za-z0-9._-]+")   # these become file names

logging.disable(logging.WARNING)


def say(line):
    print(line, flush=True)


def ensure_image():
    """A phone restart removes Apple's developer image, so put it back if needed (USB only)."""
    tool = [sys.executable, "-m", "pymobiledevice3", "mounter"]
    listed = subprocess.run(tool + ["list"], capture_output=True, text=True, timeout=45)
    if "DeveloperDiskImage" in listed.stdout:
        return
    say("MOUNTING")
    subprocess.run(tool + ["auto-mount"], capture_output=True, text=True, timeout=240, check=True)


def clamp(v):
    return max(0, min(65535, v))


def fit(width, height, box_w, box_h):
    scale = min(box_w / width, box_h / height, 1.0)
    return max(2, round(width * scale)) & ~1, max(2, round(height * scale)) & ~1


class Screen:
    """Decodes the stream and leaves the newest picture in shared memory for the app."""
    target = (430, 933)
    shared = None
    shown = False
    latest = None
    turns = 0              # quarter turns to the left that stand a sideways picture upright

    def __init__(self, vps, sps, pps, on_frame=None, on_decode_error=None):
        state = parse_sps(remove_emulation_prevention(sps[2:]))
        self.width, self.height = state.pic_width_in_luma_samples, state.pic_height_in_luma_samples
        self.on_error = on_decode_error
        self.seq = 0
        self.queue = queue.Queue(maxsize=240)
        self.stop = threading.Event()
        self.first = b"".join(b"\x00\x00\x00\x01" + n for n in (vps, sps, pps))
        threading.Thread(target=self.run, daemon=True).start()

    def feed(self, data):
        if self.first is not None:
            data, self.first = self.first + data, None
        with contextlib.suppress(queue.Full):
            self.queue.put_nowait(data)

    def close(self):
        self.stop.set()
        with contextlib.suppress(queue.Full):
            self.queue.put_nowait(None)

    def publish(self, frame):
        Screen.latest = frame
        turns = Screen.turns
        if turns:
            self.publish_turned(frame, turns)
            return
        w, h = fit(frame.width, frame.height, *Screen.target)
        plane = frame.reformat(width=w, height=h, format="bgra", interpolation="AREA").planes[0]
        row = w * 4
        data = memoryview(plane)
        if plane.line_size == row:
            Screen.shared[HEADER:HEADER + row * h] = data[:row * h]
        else:
            for y in range(h):
                at = y * plane.line_size
                Screen.shared[HEADER + y * row:HEADER + (y + 1) * row] = data[at:at + row]
        self.announce(w, h)

    def publish_turned(self, frame, turns):
        # Apple always sends a tall picture, even when the phone is held sideways.
        w, h = fit(frame.height, frame.width, *Screen.target)
        plane = frame.reformat(width=h, height=w, format="bgra", interpolation="AREA").planes[0]
        # "RGBA" only carries the four bytes along here; they stay in the order the app expects.
        small = Image.frombuffer("RGBA", (h, w), bytes(plane), "raw", "RGBA", plane.line_size, 1)
        data = small.transpose(Image.ROTATE_90 if turns == 1 else Image.ROTATE_270).tobytes()
        Screen.shared[HEADER:HEADER + len(data)] = data
        self.announce(w, h)

    def announce(self, w, h):
        self.seq = (self.seq + 1) & 0x7FFFFFFF
        struct.pack_into("<III", Screen.shared, 0, self.seq, w, h)
        if not Screen.shown:
            Screen.shown = True
            say("VIDEO")

    def run(self):
        context = av.CodecContext.create("hevc", "r")
        context.thread_type = "SLICE"
        context.flags |= av.codec.context.Flags.low_delay
        while not self.stop.is_set():
            data = self.queue.get()
            if data is None:
                return
            try:
                frames = context.decode(av.Packet(data))
                # When behind, decode everything but only draw the newest picture.
                if frames and self.queue.empty():
                    self.publish(frames[-1])
            except av.FFmpegError:
                if self.on_error is not None:
                    self.on_error()
            except Exception as ex:
                say("ERROR picture: " + type(ex).__name__ + ": " + str(ex)[:150])


class Revive:
    """The touch and button services sit quiet while only the picture flows, and Windows then drops
    their connection (WinError 10053) with the picture still fine. The next touch failed and took the
    whole link down. Now the service reconnects and the call is sent again, and the touch service is
    kept busy with a small question every few seconds so it isn't dropped in the first place."""

    PING_AFTER = 8      # seconds unused before the touch service is asked something

    def __init__(self, service, name):
        self.service, self.name = service, name
        self.generation = 0     # goes up on each reconnect: a keyboard made before it is gone
        self.used = time.monotonic()
        self.lock = asyncio.Lock()

    async def reconnect(self):
        for attempt in range(3):
            with contextlib.suppress(Exception):
                await asyncio.wait_for(self.service.close(), 2)
            try:
                await asyncio.wait_for(self.service.connect(), 5)
                self.generation += 1
                self.used = time.monotonic()
                return
            except Exception as ex:
                say(f"STAT {self.name}: reconnect {attempt + 1} failed: {type(ex).__name__}")
                await asyncio.sleep(0.3)
        raise ConnectionTerminatedError()

    async def keep_alive(self):
        while True:
            await asyncio.sleep(2)
            if time.monotonic() - self.used < self.PING_AFTER:
                continue
            async with self.lock:
                try:
                    await asyncio.wait_for(self.service.list_connected_services(), 3)
                    self.used = time.monotonic()
                except Exception as ex:
                    say(f"STAT {self.name}: keep-alive failed ({type(ex).__name__}), reconnecting")
                    with contextlib.suppress(Exception):
                        await self.reconnect()

    def __getattr__(self, attr):
        value = getattr(self.service, attr)
        if not inspect.iscoroutinefunction(value):
            return value

        async def call(*args, **kwargs):
            async with self.lock:
                self.used = time.monotonic()
                try:
                    return await getattr(self.service, attr)(*args, **kwargs)
                except (PyMobileDevice3Exception, OSError) as ex:
                    say(f"STAT {self.name}: reconnecting after {type(ex).__name__}")
                    await self.reconnect()
                    return await getattr(self.service, attr)(*args, **kwargs)
        return call


class TurnedTouch:
    """Touches arrive as window positions. The phone always wants them in its own upright positions."""

    def __init__(self, hid):
        self.hid = hid

    def __getattr__(self, name):
        return getattr(self.hid, name)

    async def send_touchscreen(self, state, x, y):
        if Screen.turns == 1:
            x, y = 65535 - y, x
        elif Screen.turns == 3:
            x, y = y, 65535 - x
        await self.hid.send_touchscreen(state, x, y)


class SoundDecoder:
    """Apple's sound arrives as AAC-ELD. The library only decodes it on a Mac, so this does it with PyAV.
    The library's config says 512 samples a frame, which the Mac ignores. Apple sends 480, so that bit is set here."""
    CONFIG = bytes([0xF8, 0xE6, 0x50, 0x00])
    complained = False

    def __init__(self, *_):
        self.context = av.CodecContext.create("aac", "r")
        self.context.extradata = self.CONFIG
        self.context.sample_rate = 48000    # without these two FFmpeg fails with "internal bug"
        self.context.layout = "stereo"
        self.resampler = av.AudioResampler("s16", "stereo", 48000)

    def decode(self, packet):
        pcm = b""
        try:
            for frame in self.context.decode(av.Packet(packet)):
                for out in self.resampler.resample(frame):
                    pcm += bytes(out.planes[0])[:out.samples * 4]
        except Exception as ex:
            if not SoundDecoder.complained:
                SoundDecoder.complained = True
                say("STAT sound: decode error " + type(ex).__name__ + ": " + str(ex)[:150])
            raise
        return pcm


vnc_server.AACELDDecoder = SoundDecoder    # the receiver rebuilds its decoder by this name after repeated errors


class WaveFormat(ctypes.Structure):
    _pack_ = 1
    _fields_ = [("tag", ctypes.c_ushort), ("channels", ctypes.c_ushort), ("rate", ctypes.c_uint), ("bytes_per_second", ctypes.c_uint),
                ("align", ctypes.c_ushort), ("bits", ctypes.c_ushort), ("extra", ctypes.c_ushort)]


class WaveHeader(ctypes.Structure):
    _fields_ = [("data", ctypes.c_void_p), ("length", ctypes.c_uint), ("recorded", ctypes.c_uint), ("user", ctypes.c_size_t),
                ("flags", ctypes.c_uint), ("loops", ctypes.c_uint), ("next", ctypes.c_void_p), ("reserved", ctypes.c_size_t)]


class Speaker:
    """Plays through the laptop's current default output. A short cushion rides out network gaps."""
    BLOCK = 3840       # 20 ms of 48 kHz stereo
    CUSHION = 4        # blocks to collect before starting, or restarting after a gap
    MOST = 16          # blocks waiting at most: beyond this the newest is dropped, to keep the delay short
    IN_QUEUE, PREPARED = 0x10, 0x02

    def __init__(self):
        self.on = True
        self.running = False
        self.pending = b""
        self.dropped = 0
        self.packets = 0
        self.peak = 0
        self.api = ctypes.windll.winmm
        self.handle = ctypes.c_void_p()
        for name in ("waveOutPrepareHeader", "waveOutUnprepareHeader", "waveOutWrite"):
            getattr(self.api, name).argtypes = [ctypes.c_void_p, ctypes.POINTER(WaveHeader), ctypes.c_uint]
        for name in ("waveOutPause", "waveOutRestart", "waveOutReset", "waveOutClose"):
            getattr(self.api, name).argtypes = [ctypes.c_void_p]
        wave = WaveFormat(1, 2, 48000, 192000, 4, 16, 0)
        failed = self.api.waveOutOpen(ctypes.byref(self.handle), 0xFFFFFFFF, ctypes.byref(wave), None, None, 0)
        if failed:
            raise OSError(f"waveOutOpen {failed}")
        self.api.waveOutPause(self.handle)
        self.memory = [ctypes.create_string_buffer(self.BLOCK) for _ in range(self.MOST)]
        self.headers = [WaveHeader(ctypes.cast(m, ctypes.c_void_p), self.BLOCK) for m in self.memory]
        for h in self.headers:
            self.api.waveOutPrepareHeader(self.handle, ctypes.byref(h), ctypes.sizeof(WaveHeader))

    def play(self, pcm):
        self.packets += 1
        if self.packets % 20 == 0:
            self.peak = max(self.peak, max(map(abs, array.array("h", pcm)[::8]), default=0))
        if not self.on:
            return
        self.pending += pcm
        while len(self.pending) >= self.BLOCK:
            self.write(self.pending[:self.BLOCK])
            self.pending = self.pending[self.BLOCK:]

    def write(self, block):
        waiting = sum(1 for h in self.headers if h.flags & self.IN_QUEUE)
        if self.running and waiting == 0:
            self.api.waveOutPause(self.handle)
            self.running = False
        if waiting >= self.MOST:
            self.dropped += 1
            return
        at = next(i for i, h in enumerate(self.headers) if not h.flags & self.IN_QUEUE)
        ctypes.memmove(self.memory[at], block, self.BLOCK)
        self.headers[at].flags = self.PREPARED
        self.api.waveOutWrite(self.handle, ctypes.byref(self.headers[at]), ctypes.sizeof(WaveHeader))
        if not self.running and waiting + 1 >= self.CUSHION:
            self.api.waveOutRestart(self.handle)
            self.running = True

    def set_on(self, on):
        self.on = on
        if not on:
            self.pending = b""
            self.api.waveOutReset(self.handle)
            self.api.waveOutPause(self.handle)
            self.running = False

    def stats(self):
        return self.packets, self.dropped, 0

    def close(self):
        self.api.waveOutReset(self.handle)
        for h in self.headers:
            self.api.waveOutUnprepareHeader(self.handle, ctypes.byref(h), ctypes.sizeof(WaveHeader))
        self.api.waveOutClose(self.handle)


class Sound:
    """The phone's sound over the same USB or Wi-Fi link as the picture. Failing here never touches the picture."""

    def __init__(self, rsd, receiver, session_id):
        self.rsd, self.receiver, self.session_id = rsd, receiver, session_id
        self.speaker = None
        self.starting = None
        self.service = None
        self.tasks = []
        self.want = False

    def set(self, on):
        self.want = on
        if self.speaker is not None:
            self.speaker.set_on(on)
        elif on and self.starting is None:
            self.starting = asyncio.create_task(self.start())

    async def start(self):
        try:
            sender_ip = self.rsd.service.address[0]
            self.service = DisplayService(self.rsd)
            await self.service.connect()
            transport, receiver_ip = open_media_receiver(self.service, (4 * 1024 * 1024, 1024 * 1024))
            answer = await self.service.start_audio_stream(
                receiver_ip=receiver_ip, receiver_port=transport.port, sender_ip=sender_ip, client_session_id=self.session_id)
            config = answer["connection"].get("streamConfig", {})
            source_port = int(config.get("SourcePort", 0))
            r = self.receiver
            r._audio_local_ssrc = int(config.get("RemoteSSRC", 0))
            r._audio_remote_ssrc = int(config.get("LocalSSRC", 0))
            r._audio_rtcp_dest = (sender_ip, source_port) if source_port else None
            r._audio_decoder = SoundDecoder()
            self.speaker = r._audio_player = Speaker()
            self.speaker.set_on(self.want)
            self.tasks = [asyncio.create_task(r._audio_udp_recv(transport)),
                          asyncio.create_task(r._audio_rtcp_send_loop(transport)),
                          asyncio.create_task(self.report())]
            say("STAT sound: stream up")
        except Exception as ex:
            say("STAT sound failed: " + type(ex).__name__ + ": " + str(ex)[:150].replace("\n", " "))

    async def report(self):
        """How much sound is arriving and how loud, for checking it works. Never the sound itself."""
        before, arrived_before = 0, 0
        while True:
            await asyncio.sleep(15)
            s = self.speaker
            arrived = self.receiver._audio_rtp_packets_received
            if arrived != arrived_before:
                say(f"STAT sound: {arrived - arrived_before} arrived, {s.packets - before} decoded, "
                    f"peak {s.peak * 100 // 32768}%, dropped {s.dropped}")
            before, arrived_before, s.peak = s.packets, arrived, 0

    async def close(self):
        if self.starting is not None:
            self.starting.cancel()
        for task in self.tasks:
            task.cancel()
        if self.speaker is not None:
            with contextlib.suppress(Exception):
                self.speaker.close()
        if self.service is not None:
            with contextlib.suppress(Exception):
                await asyncio.wait_for(self.service.__aexit__(None, None, None), 2)


class WatchedTransport:
    """Notes when the last video packet arrived."""

    def __init__(self, transport):
        self.transport = transport
        self.last = time.monotonic()

    def __getattr__(self, name):
        return getattr(self.transport, name)

    async def recv(self, *args):
        data = await self.transport.recv(*args)
        self.last = time.monotonic()
        return data


def lan_addresses():
    """This laptop's real network addresses. Tailscale (100.x) and self-assigned (169.254) ones can't reach the phone."""
    found = []
    for adapter in ifaddr.get_adapters():
        for ip in adapter.ips:
            if isinstance(ip.ip, str) and not ip.ip.startswith(("127.", "169.254.", "100.")):
                found.append(ip.ip)
    return found


# The library leaves the choice of network adapter to Windows, which picks the lowest metric: on this laptop
# Tailscale and VirtualBox come before Wi-Fi. The search then goes out where the phone can't hear it.
# These two replace the library's versions so it asks and listens on every real adapter.
async def bind_every_adapter(queue):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("0.0.0.0", bonjour.MDNS_PORT))
    for address in lan_addresses():
        with contextlib.suppress(OSError):
            sock.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP,
                            struct.pack("=4s4s", socket.inet_aton(bonjour.MDNS_MCAST_V4), socket.inet_aton(address)))
    transport, _ = await asyncio.get_running_loop().create_datagram_endpoint(
        lambda: bonjour._DatagramProtocol(queue), sock=sock)
    return transport, sock


library_send_query = bonjour._send_query_all


async def query_every_adapter(transports, packet, skip_interfaces=()):
    sent = await library_send_query(transports, packet, skip_interfaces)
    for _, sock in transports:
        if sock.family == socket.AF_INET:
            for address in lan_addresses():
                with contextlib.suppress(OSError):
                    sock.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, socket.inet_aton(address))
                    sock.sendto(packet, (bonjour.MDNS_MCAST_V4, bonjour.MDNS_PORT))
                    sent += 1
    return sent


bonjour._bind_ipv4 = bind_every_adapter
bonjour._send_query_all = query_every_adapter


def paired_phone():
    for identifier, _, _ in iter_remote_pair_records_by_identifier():
        return identifier
    return None


async def try_saved_address(identifier):
    """The phone usually keeps its address, so this reconnects without waiting for a network search."""
    try:
        with open(WIFI_ADDRESS_FILE, encoding="ascii") as saved:
            host, port = saved.read().split()
        return await asyncio.wait_for(
            create_core_device_tunnel_service_using_remotepairing(identifier, host, int(port), autopair=False), 3)
    except (OSError, ValueError, TimeoutError, asyncio.TimeoutError, asyncio.IncompleteReadError):
        return None
    except Exception as ex:
        say("STAT wifi: saved address failed: " + type(ex).__name__)
        return None


async def wifi_provider(serial, autopair=False, remotepairing_fallback=False):
    """Finds the iPhone on the local network using the pairing record saved over USB."""
    started = time.monotonic()
    identifier = paired_phone()
    if identifier is None:
        raise RuntimeError("Not paired for Wi-Fi yet: connect the cable once")
    service = await try_saved_address(identifier)
    if service is not None:
        say(f"STAT wifi: saved address worked in {time.monotonic() - started:.1f}s")
        return service, None
    deadline = started + 20
    tries = 0
    while time.monotonic() < deadline:
        with contextlib.suppress(Exception):
            if any(d.is_usb for d in await list_devices()):
                say("STAT wifi: cable plugged in, switching")
                say("RETRY")
                sys.exit(0)     # SystemExit passes through suppress; the next bridge will choose USB
        tries += 1
        with contextlib.suppress(OSError, TimeoutError, asyncio.IncompleteReadError):
            services = await get_remote_pairing_tunnel_services(bonjour_timeout=4, udid=identifier)
            if services:
                for extra in services[1:]:
                    with contextlib.suppress(Exception):
                        await extra.close()
                with contextlib.suppress(OSError):
                    with open(WIFI_ADDRESS_FILE, "w", encoding="ascii") as saved:
                        saved.write(f"{services[0].hostname} {services[0].port}")
                say(f"STAT wifi: found by search in {time.monotonic() - started:.1f}s (try {tries})")
                return services[0], None
        await asyncio.sleep(0.25)
    raise RuntimeError(f"iPhone not found on Wi-Fi after {tries} searches")


class WifiTunnel(ut.UserspaceRsdTunnel):
    async def _aopen_locked(self):
        original = ut._create_no_root_tunnel_provider
        ut._create_no_root_tunnel_provider = wifi_provider
        try:
            return await super()._aopen_locked()
        finally:
            ut._create_no_root_tunnel_provider = original


async def open_tunnel():
    """USB when the cable is in, otherwise Wi-Fi."""
    if os.path.exists("force-wifi"):
        say("LINK wifi")
        return WifiTunnel(autopair=False, remotepairing_fallback=False)
    with contextlib.suppress(Exception):
        devices = [d for d in await list_devices() if d.is_usb]
        if devices:
            say("LINK usb")
            return ut.UserspaceRsdTunnel(serial=devices[0].serial, autopair=False, remotepairing_fallback=False)
    say("LINK wifi")
    return WifiTunnel(autopair=False, remotepairing_fallback=False)


def read_stdin(loop, lines):
    for raw in sys.stdin:
        loop.call_soon_threadsafe(lines.put_nowait, raw.strip())
    loop.call_soon_threadsafe(lines.put_nowait, "q")


class Phone:
    silence_limit = NO_VIDEO_LIMIT
    started = False
    samples = []

    def __init__(self, hid, buttons):
        self.hid, self.buttons = hid, buttons
        self.x, self.y = 32768, 32768
        self.down = False
        self.keyboard = None
        self.keyboard_generation = 0
        self.held = 0
        self.sent = (self.x, self.y)
        self.last_send = 0.0
        self.scrolling = False
        self.scroll_across, self.scroll_along, self.scroll_goal, self.scroll_touched = 0, 0.0, 0.0, 0.0
        self.scroll_dir, self.scroll_speed, self.scroll_lift = 0, 0.0, 0
        self.scroll_sideways = False
        self.second_home = None
        self.bar = False

    async def send_contact(self, x, y):
        started = time.monotonic()
        await self.hid.send_touchscreen(TOUCHSCREEN_STATE_CONTACT, x, y)
        Phone.samples.append((started, time.monotonic() - started))

    def report_samples(self):
        """Logs how touches are flowing, for tuning smoothness. Positions are never logged."""
        s, Phone.samples = Phone.samples, []
        if len(s) < 5:
            return
        cost = sorted(c * 1000 for _, c in s)
        gaps = sorted((b[0] - a[0]) * 1000 for a, b in zip(s, s[1:]))
        say(f"STAT touch: {len(s)} samples, send {cost[len(cost) // 2]:.1f}ms typical {cost[-1]:.1f}ms worst, "
            f"gap {gaps[len(gaps) // 2]:.1f}ms typical {gaps[-1]:.1f}ms worst")

    async def press(self):
        self.cancel_second_home()
        # iOS ignores these touches for the home bar swipe inside apps, so the strip is read here and
        # turned into Home button presses. Exactly 65535 is the app's own Unlock drag: a mouse can't reach it.
        if 65535 - BOTTOM_ZONE <= self.y < 65535:
            self.bar, self.bar_lifted, self.bar_done = True, False, False
            self.bar_at = (self.x, self.y)
            self.bar_y, self.bar_moved = self.y, time.monotonic()
            return
        self.down = True
        self.sent = (self.x, self.y)
        await self.send_contact(self.x, self.y)

    async def home_press(self):
        await self.button(HOME_BUTTON)
        await asyncio.sleep(0.06)
        await self.button(0)

    async def go_home(self):
        """One press only closes the top layer: the App Switcher and Search both fall back to the open app.
        A second press, too late to count as a double press, finishes the job. On the Home Screen it shows page 1."""
        self.cancel_second_home()
        await self.home_press()
        self.second_home = asyncio.create_task(self.press_home_again())

    async def press_home_again(self):
        await asyncio.sleep(HOME_GAP)
        await self.home_press()
        say("STAT home: two presses")

    def cancel_second_home(self):
        """The person has moved on, so a late press would throw them out of what they just opened."""
        if self.second_home is not None and not self.second_home.done():
            self.second_home.cancel()
            say("STAT home: second press cancelled")
        self.second_home = None

    async def cards(self):
        self.cancel_second_home()
        await self.home_press()
        await asyncio.sleep(0.07)
        await self.home_press()

    async def watch_bar(self, now):
        if self.bar_done:
            return
        if self.bar_at[1] - self.y >= BAR_RISE:
            self.bar_lifted = True
        if abs(self.y - self.bar_y) > BAR_STILL:
            self.bar_y, self.bar_moved = self.y, now
        elif self.bar_lifted and now - self.bar_moved > BAR_HOLD:
            self.bar_done = True
            say("STAT bar: cards")
            await self.cards()

    async def lift_bar(self):
        self.bar = False
        if self.bar_done:
            return
        if self.bar_lifted:
            say("STAT bar: home")
            await self.go_home()
        elif abs(self.bar_at[0] - self.x) < BAR_RISE and abs(self.bar_at[1] - self.y) < BAR_RISE:
            # Just a click: the keyboard has buttons this low.
            say("STAT bar: click")
            await self.hid.send_touchscreen(TOUCHSCREEN_STATE_CONTACT, *self.bar_at)
            await asyncio.sleep(0.05)
            await self.hid.send_touchscreen(TOUCHSCREEN_STATE_RELEASE, *self.bar_at)

    async def lift(self):
        if self.bar:
            await self.lift_bar()
        elif self.down:
            self.down = False
            await self.hid.send_touchscreen(TOUCHSCREEN_STATE_RELEASE, self.x, self.y)
            self.report_samples()

    def scroll(self, notches, sideways=False):
        """Wheel and touchpad movement drive one continuous finger. Notches can be fractions of a click."""
        if self.down or self.bar or not notches:
            return
        if self.scrolling and sideways != self.scroll_sideways:
            return    # one finger can't go both ways at once; the next gesture can
        now = time.monotonic()
        direction = 1 if notches > 0 else -1
        delta = notches * WHEEL_STEP
        if not self.scrolling:
            self.scrolling = True
            self.scroll_sideways = sideways
            along, self.scroll_across = (self.x, self.y) if sideways else (self.y, self.x)
            self.scroll_along = float(max(SCROLL_START, min(65535 - SCROLL_START, along)))
            self.scroll_goal = self.scroll_along
            self.scroll_speed, self.scroll_lift = 0.0, 0
        elif direction != self.scroll_dir:
            self.scroll_goal = self.scroll_along
            self.scroll_speed = 0.0
        else:
            gap = max(now - self.scroll_touched, 0.004)
            self.scroll_speed = 0.5 * self.scroll_speed + 0.5 * delta / gap if gap < FLING_GAP else 0.0
        if abs(notches) >= 2:
            self.scroll_speed = delta / 0.05    # several clicks at once: a hard flick
        self.scroll_dir = direction
        self.scroll_goal += delta
        self.scroll_touched = now

    async def step_scroll(self, now):
        low, high = SCROLL_EDGE, 65535 - SCROLL_EDGE
        direction = self.scroll_dir
        limit = high if direction > 0 else low
        if self.scroll_lift:
            # iOS only closes an app card or keeps a list gliding if the finger lifts while moving.
            step = max(abs(self.scroll_speed) * PUMP_INTERVAL, FLING_STEP) * direction
            self.scroll_along = float(max(low, min(high, self.scroll_along + step)))
            self.scroll_lift -= 1
            if self.scroll_lift == 0 or self.scroll_along == limit:
                await self.end_scroll()
            else:
                await self.send_contact(*self.scroll_point())
            return
        idle = now - self.scroll_touched
        if idle > SCROLL_LIFT_AFTER and abs(self.scroll_speed) >= FLING_SPEED:
            self.scroll_lift = LIFT_SAMPLES
            return
        if (limit - self.scroll_along) * direction <= 40 and (self.scroll_goal - limit) * direction > 0:
            # The finger ran out of screen with more scrolling to do, so it picks up and starts again.
            left = max(-WHEEL_STEP * 8, min(WHEEL_STEP * 8, self.scroll_goal - limit))
            await self.hid.send_touchscreen(TOUCHSCREEN_STATE_RELEASE, *self.scroll_point())
            self.scroll_along = float(SCROLL_REGRAB if direction > 0 else 65535 - SCROLL_REGRAB)
            self.scroll_goal = self.scroll_along + left
            return
        remaining = self.scroll_goal - self.scroll_along
        if abs(remaining) > 40:
            self.scroll_along = float(max(low, min(high, self.scroll_along + remaining * SCROLL_EASE)))
            await self.send_contact(*self.scroll_point())
        elif idle > SCROLL_IDLE:
            await self.end_scroll()

    async def pump(self):
        """Sends touch positions at a steady rate. An even rhythm is what makes movement feel smooth."""
        while True:
            await asyncio.sleep(PUMP_INTERVAL)
            now = time.monotonic()
            if self.bar:
                await self.watch_bar(now)
            elif self.down:
                if (self.x, self.y) != self.sent or now - self.last_send > HOLD_REFRESH:
                    self.sent = (self.x, self.y)
                    self.last_send = now
                    await self.send_contact(self.x, self.y)
            elif self.scrolling:
                await self.step_scroll(now)

    def scroll_point(self):
        along = int(self.scroll_along)
        return (along, self.scroll_across) if self.scroll_sideways else (self.scroll_across, along)

    async def end_scroll(self):
        self.scrolling = False
        await self.hid.send_touchscreen(TOUCHSCREEN_STATE_RELEASE, *self.scroll_point())
        self.report_samples()

    async def keys(self, mods, usages):
        if mods & 0x88 and usages == [HOME_KEY]:
            # Command+H: the real Home button is more dependable than the shortcut.
            await self.go_home()
            return
        if self.keyboard is not None and self.keyboard_generation != self.hid.generation:
            self.keyboard = None    # made on a connection that has since been replaced
        if self.keyboard is None:
            if not mods and not usages:
                return
            self.keyboard = await self.hid.create_keyboard_service()
            self.keyboard_generation = self.hid.generation
        modifiers = [0xE0 + bit for bit in range(8) if mods & (1 << bit)]
        before = self.hid.generation
        if modifiers and usages:
            # iOS misses a modifier that arrives in the same report as its key.
            await self.hid.send_keyboard(self.keyboard, modifiers)
            await asyncio.sleep(0.03)
        await self.hid.send_keyboard(self.keyboard, modifiers + usages)
        if self.hid.generation != before:
            # The connection was replaced during the send, so it went to the old keyboard: send it again.
            self.keyboard = await self.hid.create_keyboard_service()
            self.keyboard_generation = self.hid.generation
            await self.hid.send_keyboard(self.keyboard, modifiers + usages)

    async def button(self, usage):
        if self.held:
            await self.buttons.send_button(CONSUMER_PAGE, self.held, HID_BUTTON_STATE_UP)
        self.held = usage
        if usage:
            await self.buttons.send_button(CONSUMER_PAGE, usage, HID_BUTTON_STATE_DOWN)

    async def let_go(self):
        self.cancel_second_home()
        self.bar = False    # leaving must never count as lifting the bar
        await self.lift()
        if self.scrolling:
            await self.end_scroll()
        await self.keys(0, [])
        await self.button(0)


async def rotate(rsd, direction):
    try:
        async with OrientationService(rsd) as service:
            answer = await service.rotate(direction)
        say("TURNED " + str(answer.get("currentDeviceOrientation")) + " locked=" + str(answer.get("currentDeviceOrientationLocked")))
    except Exception as ex:
        say("STAT rotate failed: " + type(ex).__name__ + ": " + str(ex)[:150].replace("\n", " "))


async def watch_orientation(rsd, phone):
    """Follows which way up the phone's screen is. Only asks; sends nothing to the screen."""
    last = None
    service = None
    while True:
        try:
            if service is None:
                service = SpringBoardServicesService(lockdown=rsd)
            now = int(await asyncio.wait_for(service.get_interface_orientation(), 3))
            if now != last:
                last = now
                say("STAT orientation " + str(now))
                turns = {3: 1, 4: 3}.get(now, 0)
                if turns != Screen.turns:
                    await phone.let_go()     # a finger held across the turn would land somewhere else
                    Screen.turns = turns
                say("ORIENT " + ("1" if turns else "0"))
        except asyncio.CancelledError:
            raise
        except Exception as ex:
            say("STAT orientation failed: " + type(ex).__name__ + ": " + str(ex)[:120])
            service = None
            await asyncio.sleep(10)
        await asyncio.sleep(0.5)


async def open_app(rsd, bundle):
    try:
        async with AppServiceService(rsd) as apps:
            await apps.launch_application(bundle, kill_existing=False)
        say("OPENED")
    except Exception as ex:
        say("OPENFAILED " + type(ex).__name__)


async def send_apps(rsd):
    """Names and icons for the laptop. Only asks; nothing changes on the phone."""
    try:
        async with InstallationProxyService(lockdown=rsd) as proxy:
            found = await asyncio.wait_for(proxy.browse(options={
                "ApplicationType": "Any",
                "ReturnAttributes": ["CFBundleIdentifier", "CFBundleDisplayName", "CFBundleName", "SBAppTags", "UIFileSharingEnabled"]}), 20)
        bundles = []
        for app in found:
            bundle = app.get("CFBundleIdentifier")
            name = app.get("CFBundleDisplayName") or app.get("CFBundleName") or ""
            # Some names carry invisible direction marks, which would upset sorting and search.
            name = "".join(c for c in name if unicodedata.category(c) != "Cf").strip()
            if "hidden" in (app.get("SBAppTags") or []) or bundle in NOT_APPS:
                continue
            if bundle and name and SAFE_BUNDLE.fullmatch(bundle):
                bundles.append(bundle)
                # base64 because app names can be in any language and this pipe isn't Unicode.
                say("APP " + bundle + " " + base64.b64encode(name.encode("utf-8")).decode("ascii"))
                if app.get("UIFileSharingEnabled"):
                    say("APPSHARE " + bundle)
        say("APPSDONE")
        os.makedirs(ICON_DIR, exist_ok=True)
        board, added = None, 0
        for bundle in bundles:
            file = os.path.join(ICON_DIR, bundle + ".png")
            if os.path.exists(file):
                continue
            if board is None:
                board = SpringBoardServicesService(lockdown=rsd)
            with contextlib.suppress(asyncio.TimeoutError):
                data = await asyncio.wait_for(board.get_icon_pngdata(bundle), 5)
                if data:
                    with open(file, "wb") as out:
                        out.write(data)
                    added += 1
        if added:
            say("ICONS")
    except asyncio.CancelledError:
        raise
    except Exception as ex:
        say("STAT apps failed: " + type(ex).__name__ + ": " + str(ex)[:120])


async def find_photos(afc):
    """Everything in the camera roll, newest first. The roll only holds what is stored on the phone itself."""
    found = []
    for folder in await afc.listdir("/DCIM"):
        if folder in (".", ".."):
            continue
        base = "/DCIM/" + folder
        if not await afc.isdir(base):
            continue
        for name in await afc.listdir(base):
            if os.path.splitext(name)[1].lower() in PHOTO_TYPES:
                info = await afc.stat(base + "/" + name)
                found.append((info["st_birthtime"], base + "/" + name, folder, name, info["st_size"]))
    found.sort(key=lambda item: item[0], reverse=True)
    return found


def safe_windows_name(name):
    """Treat a phone-provided media name as data, never as a laptop path."""
    name = os.path.basename(str(name).replace("\\", "/"))
    name = "".join("_" if ord(c) < 32 or c in '<>:"/\\|?*' else c for c in name).rstrip(" .")
    if not name or name in (".", ".."):
        name = "photo"
    if os.path.splitext(name)[0].upper() in {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    }:
        name = "_" + name
    return name[-150:]


def photo_target(folder, device_folder, name, size):
    """Return a contained, non-overwriting laptop path and whether an equal-size copy exists."""
    root = os.path.abspath(folder)
    clean = safe_windows_name(name)
    stem, ext = os.path.splitext(clean)
    device_folder = safe_windows_name(device_folder)

    def candidate(filename):
        path = os.path.abspath(os.path.join(root, filename))
        if os.path.commonpath((root, path)) != root:
            raise ValueError("photo name escaped the selected folder")
        return path

    path = candidate(clean)
    if not os.path.exists(path):
        return path, False
    if os.path.getsize(path) == size:
        return path, True

    base = stem + "_" + device_folder
    path = candidate(base + ext)
    number = 2
    while os.path.exists(path):
        if os.path.getsize(path) == size:
            return path, True
        path = candidate(base + "_" + str(number) + ext)
        number += 1
    return path, False


async def copy_one(afc, source, target, size, when, progress):
    part = target + ".part"
    handle = await afc.fopen(source, "r")
    try:
        with open(part, "wb") as out:
            left = size
            while left > 0:
                data = await afc.fread(handle, min(READ_SIZE, left))
                if not data:
                    raise OSError("the file ended early")
                await asyncio.to_thread(out.write, data)
                left -= len(data)
                progress(len(data))
        os.replace(part, target)
        stamp = when.timestamp()
        os.utime(target, (stamp, stamp))    # keeps the date it was taken for sorting on the laptop
    finally:
        with contextlib.suppress(Exception):
            await afc.fclose(handle)
        with contextlib.suppress(OSError):
            os.remove(part)


async def copy_photos(rsd, how, folder):
    """how: a number means the newest few, "new" means everything not yet on the laptop. File names are never reported."""
    copied = skipped = failed = 0
    reason = ""
    try:
        try:
            os.makedirs(folder, exist_ok=True)
        except OSError as ex:
            say("STAT photos: folder: " + type(ex).__name__)
            say("PHOTOSFAILED folder 0 0")
            return
        async with AfcService(lockdown=rsd) as afc:
            say("PHOTOS 0 0 0 0")
            found = await find_photos(afc)
            if how != "new":
                found = found[:int(how)]
            work = []
            for when, source, device_folder, name, size in found:
                target, have = photo_target(folder, device_folder, name, size)
                if have:
                    skipped += 1
                else:
                    work.append((when, source, target, size))
            total = sum(item[3] for item in work)
            free = shutil.disk_usage(folder).free
            if total > free:
                say(f"PHOTOSFAILED space {total} {free}")
                return
            done, last = 0, 0.0

            def progress(count):
                nonlocal done, last
                done += count
                now = time.monotonic()
                if now - last > 0.25:
                    last = now
                    say(f"PHOTOS {copied + failed} {len(work)} {done} {total}")

            for when, source, target, size in work:
                before = done
                try:
                    await copy_one(afc, source, target, size, when, progress)
                    copied += 1
                except OSError as ex:
                    # A laptop problem such as a full disk would hit every file, so stop instead of repeating it.
                    say("STAT photos: laptop: " + type(ex).__name__)
                    reason = "laptop"
                    failed += 1
                    break
                except asyncio.CancelledError:
                    raise
                except Exception as ex:
                    say("STAT photos: phone: " + type(ex).__name__)
                    failed += 1
                    done = before + size
        say(f"PHOTOSDONE {copied} {skipped} {failed} {reason or '-'}")
    except asyncio.CancelledError:
        say(f"PHOTOSDONE {copied} {skipped} {failed} cancelled")
        raise
    except Exception as ex:
        say("STAT photos failed: " + type(ex).__name__ + ": " + str(ex)[:100].replace(folder, "folder"))
        say("PHOTOSFAILED link 0 0")


def free_name(names, wanted):
    """Never overwrites something already on the phone."""
    if wanted not in names:
        return wanted
    stem, ext = os.path.splitext(wanted)
    number = 1
    while f"{stem} ({number}){ext}" in names:
        number += 1
    return f"{stem} ({number}){ext}"


async def send_one(afc, path, name, progress):
    # Named .part until complete, so an app never sees half a file.
    part, target = "/Documents/." + name + ".part", "/Documents/" + name
    handle = await afc.fopen(part, "w")
    try:
        with open(path, "rb") as source:
            while True:
                data = await asyncio.to_thread(source.read, READ_SIZE)
                if not data:
                    break
                await afc.fwrite(handle, data)
                progress(len(data))
    except BaseException:
        with contextlib.suppress(Exception):
            await afc.fclose(handle)
        handle = None
        with contextlib.suppress(Exception):
            await afc.rm_single(part, force=True)
        raise
    finally:
        if handle is not None:
            await afc.fclose(handle)
    await afc.rename(part, target)


async def send_files(rsd, bundle, paths):
    """Into the Documents folder of an app that offers file sharing. File names are never reported."""
    sent = failed = 0
    try:
        afc = await HouseArrestService.create(rsd, bundle, documents_only=True)
        try:
            names = set(await afc.listdir("/Documents"))
            work = []
            for path in paths:
                if os.path.isfile(path):
                    work.append((path, os.path.getsize(path)))
                else:
                    failed += 1
            total = sum(item[1] for item in work)
            free = (await afc.get_device_info()).get("FSFreeBytes")
            if free is not None and total > int(free):
                say(f"SENDFAILED space {total} {free}")
                return
            done, last = 0, 0.0

            def progress(count):
                nonlocal done, last
                done += count
                now = time.monotonic()
                if now - last > 0.25:
                    last = now
                    say(f"SEND {sent + failed} {len(work)} {done} {total}")

            say(f"SEND 0 {len(work)} 0 {total}")
            for path, size in work:
                before = done
                name = free_name(names, os.path.basename(path))
                try:
                    await send_one(afc, path, name, progress)
                    names.add(name)
                    sent += 1
                except asyncio.CancelledError:
                    raise
                except Exception as ex:
                    say("STAT send: " + type(ex).__name__)
                    failed += 1
                    done = before + size
        finally:
            with contextlib.suppress(Exception):
                await afc.aclose()
        say(f"SENDDONE {sent} {failed} -")
    except asyncio.CancelledError:
        say(f"SENDDONE {sent} {failed} cancelled")
        raise
    except Exception as ex:
        say("STAT send failed: " + type(ex).__name__ + ": " + str(ex)[:100])
        say("SENDFAILED link 0 0")


def save_picture(path):
    """The path comes only from the app, which also chooses the folder."""
    frame = Screen.latest
    if frame is None:
        say("SHOTFAILED no picture yet")
        return
    try:
        frame.to_image().rotate(90 * Screen.turns, expand=True).save(path)
        say("SHOT " + path)
    except Exception as ex:
        say("SHOTFAILED " + type(ex).__name__ + ": " + str(ex)[:120].replace(path, "file"))


async def run_commands(phone, lines, transport, tasks, rsd, sound):
    pending = None
    listing = None
    copying = None
    sending = None
    while True:
        line, pending = pending, None
        if line is None:
            try:
                line = await asyncio.wait_for(lines.get(), 1.0)
            except asyncio.TimeoutError:
                for task in tasks:
                    if task.done():
                        raise RuntimeError("video stream stopped")
                if time.monotonic() - transport.last > Phone.silence_limit:
                    raise RuntimeError("stream went silent")
                continue
        p = line.split(" ")
        op = p[0]
        if op == "m":
            # Only the newest position matters when moves arrive faster than they can be sent.
            while not lines.empty():
                following = lines.get_nowait()
                if following.startswith("m "):
                    p = following.split(" ")
                else:
                    pending = following
                    break
            phone.x, phone.y = clamp(int(p[1])), clamp(int(p[2]))
        elif op == "d":
            await phone.press()
        elif op == "u":
            await phone.lift()
        elif op == "w":
            phone.scroll(float(p[1]))
        elif op == "h":
            phone.scroll(float(p[1]), sideways=True)
        elif op == "c":
            await phone.cards()
        elif op == "P":
            # The folder is base64 because this pipe isn't Unicode.
            if copying is None or copying.done():
                copying = asyncio.create_task(copy_photos(rsd, p[1], base64.b64decode(p[2]).decode("utf-8")))
        elif op == "F":
            if sending is None or sending.done():
                paths = [base64.b64decode(item).decode("utf-8") for item in p[2].split(",")]
                sending = asyncio.create_task(send_files(rsd, p[1], paths))
        elif op == "Fc":
            if sending is not None and not sending.done():
                sending.cancel()
        elif op == "Pc":
            if copying is not None and not copying.done():
                copying.cancel()
        elif op == "l":
            if listing is None or listing.done():
                listing = asyncio.create_task(send_apps(rsd))
        elif op == "k":
            usages = [int(u) for u in p[2].split(",") if u] if len(p) > 2 else []
            await phone.keys(int(p[1]), usages)
        elif op == "p":
            await phone.button(int(p[1]))
        elif op == "s":
            await phone.button(int(p[1]))
            await asyncio.sleep(0.06)
            await phone.button(0)
        elif op == "a":
            sound.set(p[1] == "1")
        elif op == "r":
            await rotate(rsd, p[1])
        elif op == "o":
            await open_app(rsd, p[1])
        elif op == "x":
            save_picture(line[2:])
        elif op == "z":
            Screen.target = (int(p[1]), int(p[2]))   # fit() never goes above the phone's own size
        elif op == "q":
            return


async def stream(rsd, lines):
    display = DisplayService(rsd)
    await display.__aenter__()
    raw, receiver_ip = open_media_receiver(display, (8 * 1024 * 1024, 4 * 1024 * 1024))
    transport = WatchedTransport(raw)
    tasks = []
    session_id = uuid.uuid4()
    sound = None
    try:
        answer = await asyncio.wait_for(display.start_video_stream(
            receiver_ip=receiver_ip, receiver_port=transport.port, sender_ip=rsd.service.address[0],
            display_id=1, client_session_id=session_id, allow_rtcp_fb=False, ltrp_enabled=False), 15)
        receiver = VncStreamServer(rsd, bind="127.0.0.1", audio=False, decoder="av")
        receiver._transcoder_cls = Screen
        receiver._loop = asyncio.get_running_loop()
        config = answer["connection"].get("streamConfig", {})
        receiver._local_ssrc = int(config.get("RemoteSSRC", 0))
        receiver._remote_ssrc = int(config.get("LocalSSRC", 0))
        source_port = int(config.get("SourcePort", 0))
        receiver._rtcp_dest = (rsd.service.address[0], source_port) if source_port else None
        receiver._active_transport = transport
        receiver._broadcast_frame = lambda *_: None
        tasks = [asyncio.create_task(receiver._udp_recv_and_pipe(transport)),
                 asyncio.create_task(receiver._rtcp_send_loop(transport))]
        reporter = asyncio.create_task(report_rate(transport))
        hid = UniversalHIDServiceService(rsd)
        await hid.connect()
        buttons = IndigoHIDService(rsd)
        await buttons.connect()
        touch, presses = Revive(hid, "touch"), Revive(buttons, "buttons")
        phone = Phone(TurnedTouch(touch), presses)
        sound = Sound(rsd, receiver, session_id)
        tasks.append(asyncio.create_task(phone.pump()))
        tasks.append(asyncio.create_task(touch.keep_alive()))
        tasks.append(asyncio.create_task(watch_orientation(rsd, phone)))
        Phone.started = True
        say("READY")
        try:
            await run_commands(phone, lines, transport, tasks, rsd, sound)
        finally:
            await asyncio.wait_for(phone.let_go(), 2)
    finally:
        for task in tasks:
            task.cancel()
        with contextlib.suppress(NameError):
            reporter.cancel()
        if sound is not None:
            await sound.close()
        with contextlib.suppress(Exception):
            await asyncio.wait_for(display.stop_media_stream(stop_all=True), 3)
        with contextlib.suppress(Exception):
            transport.close()
        with contextlib.suppress(Exception):
            await asyncio.wait_for(display.__aexit__(None, None, None), 2)


async def report_rate(transport):
    """Logs frame rate and network gaps once a minute, for diagnosing freezes. No screen contents."""
    previous = 0
    while True:
        await asyncio.sleep(60)
        seq = struct.unpack_from("<I", Screen.shared, 0)[0]
        say(f"STAT {(seq - previous) & 0x7FFFFFFF} frames in the last minute")
        previous = seq


def tune_timing():
    """Windows timers tick every 15.6ms by default, far too coarse for even touch samples."""
    ctypes.windll.winmm.timeBeginPeriod(1)
    sys.setswitchinterval(0.001)


async def main():
    tune_timing()
    Screen.shared = mmap.mmap(-1, HEADER + MAX_W * MAX_H * 4, tagname=SHARED_NAME)
    loop = asyncio.get_running_loop()
    lines = asyncio.Queue()
    threading.Thread(target=read_stdin, args=(loop, lines), daemon=True).start()
    tunnel = await open_tunnel()
    usb = not isinstance(tunnel, WifiTunnel)
    if not usb:
        Phone.silence_limit = WIFI_SILENCE_LIMIT
    rsd = await tunnel.aopen()
    failure = None
    try:
        await stream(rsd, lines)
    except Exception as ex:
        failure = ex
    finally:
        await tunnel.aclose()
    if failure is not None:
        # After a phone restart Apple's image is missing, which shows up as a failed stream.
        if usb and not Phone.started:
            ensure_image()
        raise failure


try:
    asyncio.run(main())
except Exception as ex:
    with contextlib.suppress(Exception):
        import traceback
        with open(os.path.join(os.environ["APPDATA"], "iPhoneControl", "bridge-last-error.txt"), "w", encoding="utf-8") as f:
            f.write(time.strftime("%H:%M:%S ") + "".join(traceback.format_exception(ex)))
    say("ERROR " + type(ex).__name__ + ": " + str(ex)[:200].replace("\n", " "))
    sys.exit(1)
