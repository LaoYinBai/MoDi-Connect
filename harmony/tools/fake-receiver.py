#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
MoDi fake receiver - a tiny stand-in for the Windows MoDi Connect application.

It speaks the same MoDi 0.1.1 wire format on the same ports, so a phone running
"MoDi Connect for HarmonyOS" can complete the handshake and stream audio into
this script, without installing anything on the PC.

What it does
    1. answers mDNS queries for _modi._udp so the phone *discovers* it
    2. answers HELLO on UDP 12347 with HELLO_ACK (same route + session id)
    3. answers ROUTE with ROUTE_ACK, and DATA disconnect requests with an ACK
    4. counts AUDIO packets on UDP 12345 and prints bitrate / sequence health

Usage
    py fake-receiver.py                 # discovery + protocol, 0.0.0.0
    py fake-receiver.py --no-mdns       # protocol only, type the IP in the app
    py fake-receiver.py --selftest      # verify this script against itself

No third party packages, no writes to disk, no network access beyond the LAN.
"""

import argparse
import os
import random
import socket
import struct
import sys
import threading
import time

MAGIC = 0x4C414242
VERSION = 2
HEADER = struct.Struct(">IBBBII")  # magic, version, type, link, seq, payload len
HEADER_SIZE = HEADER.size  # 15

TYPE_HELLO = 1
TYPE_HELLO_ACK = 2
TYPE_HELLO_NACK = 3
TYPE_ROUTE = 4
TYPE_ROUTE_ACK = 5
TYPE_AUDIO = 6
TYPE_DATA = 7

TYPE_NAMES = {
    TYPE_HELLO: "HELLO",
    TYPE_HELLO_ACK: "HELLO_ACK",
    TYPE_HELLO_NACK: "HELLO_NACK",
    TYPE_ROUTE: "ROUTE",
    TYPE_ROUTE_ACK: "ROUTE_ACK",
    TYPE_AUDIO: "AUDIO",
    TYPE_DATA: "DATA",
}

LINK_NAMES = {1: "LAN", 2: "WIFI_DIRECT", 3: "BLUETOOTH", 4: "USB"}

AUDIO_PORT = 12345
HANDSHAKE_PORT = 12347
MDNS_GROUP = "224.0.0.251"
MDNS_PORT = 5353
SERVICE = "_modi._udp.local"
INSTANCE = "MoDi-Fake-Computer"
HOST_NAME = "modi-fake.local"

QUIET = False


def log(line):
    if not QUIET:
        sys.stdout.write(line + "\n")
        sys.stdout.flush()


# ---------------------------------------------------------------- protocol ---

def encode_packet(ptype, link, seq, payload):
    head = HEADER.pack(MAGIC, VERSION, ptype, link, seq & 0xFFFFFFFF, len(payload))
    return head + payload


def decode_packet(data):
    if len(data) < HEADER_SIZE:
        return None
    magic, version, ptype, link, seq, plen = HEADER.unpack_from(data, 0)
    if magic != MAGIC or version != VERSION:
        return None
    if plen != len(data) - HEADER_SIZE:
        return None
    return ptype, link, seq, data[HEADER_SIZE:]


# --------------------------------------------------------------------- mDNS ---

def _name(text):
    """Encode a dotted name as a series of length-prefixed labels."""
    out = b""
    for label in text.split("."):
        if label == "":
            continue
        raw = label.encode("utf-8")
        out += bytes([len(raw)]) + raw
    return out + b"\x00"


def _record(name, rtype, rclass, ttl, rdata):
    return _name(name) + struct.pack(">HHIH", rtype, rclass, ttl, len(rdata)) + rdata


def _local_ip():
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        probe.connect(("8.8.8.8", 53))
        return probe.getsockname()[0]
    except OSError:
        return "127.0.0.1"
    finally:
        probe.close()


def build_mdns_answer(ip, service_port):
    """A complete PTR/SRV/TXT/A answer set for one service instance."""
    srv = struct.pack(">HHH", 0, 0, service_port) + _name(HOST_NAME)
    txt = bytes([len(b"model=fake")]) + b"model=fake" + bytes([0])
    answers = [
        _record(SERVICE, 12, 1, 120, _name(INSTANCE + "." + SERVICE)),          # PTR
        _record(INSTANCE + "." + SERVICE, 33, 1, 120, srv),                     # SRV
        _record(INSTANCE + "." + SERVICE, 16, 1, 120, txt),                     # TXT
        _record(HOST_NAME, 1, 1, 120, socket.inet_aton(ip)),                    # A
    ]
    header = struct.pack(">HHHHHH", 0, 0x8400, 0, len(answers), 0, 0)
    return header + b"".join(answers)


class Mdns(object):
    """Minimal responder: answers PTR/SRV/TXT/A for our instance, and announces."""

    def __init__(self, ip, service_port):
        self.ip = ip
        self.service_port = service_port
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind(("", MDNS_PORT))
        group = socket.inet_aton(MDNS_GROUP)
        self.sock.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP, group + socket.inet_aton("0.0.0.0"))
        self.sock.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 255)
        self.sock.settimeout(1.0)
        self.running = True
        self.answer = build_mdns_answer(ip, service_port)

    def start(self):
        threading.Thread(target=self._loop, daemon=True).start()
        self._announce()

    def _announce(self):
        try:
            self.sock.sendto(self.answer, (MDNS_GROUP, MDNS_PORT))
            self.sock.sendto(self.answer, (MDNS_GROUP, MDNS_PORT))
        except OSError:
            pass

    def _loop(self):
        while self.running:
            try:
                data, addr = self.sock.recvfrom(4096)
            except socket.timeout:
                continue
            except OSError:
                break
            if len(data) < 12 or (data[2] & 0x80):  # skip responses
                continue
            if _name(SERVICE) in data.lower():
                try:
                    self.sock.sendto(self.answer, (MDNS_GROUP, MDNS_PORT))
                except OSError:
                    pass

    def stop(self):
        self.running = False
        try:
            self.sock.close()
        except OSError:
            pass


# ---------------------------------------------------------------- receiver ---

class Receiver(object):
    def __init__(self, bind_ip, with_mdns):
        self.bind_ip = bind_ip
        self.with_mdns = with_mdns
        self.running = True
        self.audio_packets = 0
        self.audio_bytes = 0
        self.last_seq = None
        self.seq_errors = 0
        self.missing = 0
        self.session = None
        self.route = None
        self.mdns = None

    # -- sockets --
    def _bind(self, port):
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.bind((self.bind_ip, port))
        sock.settimeout(0.5)
        return sock

    def run(self):
        handshake = self._bind(HANDSHAKE_PORT)
        audio = self._bind(AUDIO_PORT)
        ip = _local_ip()
        log("MoDi fake receiver")
        log("  local address : %s" % ip)
        log("  handshake     : udp %d" % HANDSHAKE_PORT)
        log("  audio         : udp %d" % AUDIO_PORT)
        if self.with_mdns:
            try:
                self.mdns = Mdns(ip, AUDIO_PORT)
                self.mdns.start()
                log("  mDNS          : advertising %s as %s" % (SERVICE, INSTANCE))
            except OSError as exc:
                log("  mDNS          : unavailable (%s), type the IP in the app instead" % exc)
                self.mdns = None
        log("")
        log("waiting for the phone to connect ...")

        threading.Thread(target=self._audio_loop, args=(audio,), daemon=True).start()
        self._handshake_loop(handshake)

    def _handshake_loop(self, sock):
        while self.running:
            try:
                data, addr = sock.recvfrom(65535)
            except socket.timeout:
                continue
            except OSError:
                break
            packet = decode_packet(data)
            if packet is None:
                log("  [%s] dropped malformed datagram (%d bytes)" % (addr[0], len(data)))
                continue
            ptype, link, seq, payload = packet
            name = TYPE_NAMES.get(ptype, "type=%d" % ptype)

            if ptype == TYPE_HELLO:
                if len(payload) >= 17:
                    self.session = payload[1:17]
                    self.route = payload[0]
                reply_payload = payload[0:1] + (self.session or b"\x00" * 16)
                sock.sendto(encode_packet(TYPE_HELLO_ACK, link, 0, reply_payload), addr)
                log("  [%s] HELLO link=%s route=%s -> HELLO_ACK"
                    % (addr[0], LINK_NAMES.get(link, link), payload[0] if payload else "?"))
            elif ptype == TYPE_ROUTE:
                self.route = payload[0] if payload else None
                sock.sendto(encode_packet(TYPE_ROUTE_ACK, link, 0, b""), addr)
                log("  [%s] ROUTE -> %s, ROUTE_ACK" % (addr[0], self.route))
            elif ptype == TYPE_DATA:
                reply = b""
                if len(payload) == 24 and payload[0] == 0x0F:
                    action = payload[3]
                    if action == 1:  # DISCONNECT_REQUEST
                        reply = bytearray(payload)
                        reply[3] = 2  # ACK
                        reply[23] = 1  # ACCEPTED
                    log("  [%s] DATA control action=%d" % (addr[0], action))
                if reply:
                    sock.sendto(encode_packet(TYPE_DATA, link, 0, bytes(reply)), addr)
            else:
                log("  [%s] %s (ignored)" % (addr[0], name))

    def _audio_loop(self, sock):
        window_start = time.time()
        window_packets = 0
        window_bytes = 0
        announced = False
        while self.running:
            try:
                data, _addr = sock.recvfrom(65535)
            except socket.timeout:
                data = None
            except OSError:
                break
            if data is not None:
                packet = decode_packet(data)
                if packet is not None:
                    ptype, link, seq, payload = packet
                    if ptype == TYPE_AUDIO:
                        self.audio_packets += 1
                        self.audio_bytes += len(payload)
                        window_packets += 1
                        window_bytes += len(payload)
                        if self.last_seq is not None:
                            expected = (self.last_seq + 1) & 0xFFFFFFFF
                            if seq != expected:
                                if seq > expected:
                                    self.missing += seq - expected
                                self.seq_errors += 1
                        self.last_seq = seq
                        if not announced:
                            announced = True
                            log("  first AUDIO packet: %d bytes payload, link=%s"
                                % (len(payload), LINK_NAMES.get(link, link)))
            now = time.time()
            if now - window_start >= 1.0:
                kbps = window_bytes * 8 / 1000.0 / (now - window_start)
                log("  audio  %5.1f pkt/s  %7.1f kbps  total=%d pkt  gaps=%d  missing=%d"
                    % (window_packets / (now - window_start), kbps,
                       self.audio_packets, self.seq_errors, self.missing))
                window_start = now
                window_packets = 0
                window_bytes = 0


# ---------------------------------------------------------------- selftest ---

def selftest():
    """Runs the receiver against itself: HELLO, ROUTE, DATA, and one AUDIO burst."""
    global QUIET
    QUIET = True
    receiver = Receiver("127.0.0.1", with_mdns=False)
    threading.Thread(target=receiver.run, daemon=True).start()
    time.sleep(0.6)

    sid = bytes(random.getrandbits(8) for _ in range(16))
    results = []

    def expect(name, cond):
        results.append((name, bool(cond)))

    client = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    client.settimeout(2.0)

    # HELLO -> HELLO_ACK echoing route + session id
    hello = encode_packet(TYPE_HELLO, 1, 0, bytes([2]) + sid)
    client.sendto(hello, ("127.0.0.1", HANDSHAKE_PORT))
    data, _ = client.recvfrom(65535)
    ptype, _link, _seq, payload = decode_packet(data)
    expect("HELLO_ACK type", ptype == TYPE_HELLO_ACK)
    expect("HELLO_ACK session echo", payload == bytes([2]) + sid)

    # ROUTE -> ROUTE_ACK
    client.sendto(encode_packet(TYPE_ROUTE, 1, 0, bytes([3])), ("127.0.0.1", HANDSHAKE_PORT))
    data, _ = client.recvfrom(65535)
    ptype, _l, _s, payload = decode_packet(data)
    expect("ROUTE_ACK type", ptype == TYPE_ROUTE_ACK and payload == b"")
    expect("route applied", receiver.route == 3)

    # DATA disconnect request -> ACK, result ACCEPTED
    control = bytearray(24)
    control[0] = 0x0F
    control[1] = 0x01
    control[2] = 0x01
    control[3] = 0x01
    control[4:20] = sid
    control[20] = 1
    control[21] = 2
    control[22] = 1
    control[23] = 0
    client.sendto(encode_packet(TYPE_DATA, 1, 0, bytes(control)), ("127.0.0.1", HANDSHAKE_PORT))
    data, _ = client.recvfrom(65535)
    ptype, _l, _s, payload = decode_packet(data)
    expect("DATA ACK type", ptype == TYPE_DATA)
    expect("DATA ACK action/result", payload[3] == 2 and payload[23] == 1)

    # AUDIO burst -> counters move
    audio_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    for i in range(50):
        audio_sock.sendto(encode_packet(TYPE_AUDIO, 1, i, b"\xa0" * 320),
                          ("127.0.0.1", AUDIO_PORT))
        time.sleep(0.002)
    time.sleep(0.4)
    expect("audio packets counted", receiver.audio_packets == 50)
    expect("audio bytes counted", receiver.audio_bytes == 50 * 320)
    expect("no sequence gaps", receiver.seq_errors == 0)

    # mDNS answer decodes
    answer = build_mdns_answer("192.168.1.50", AUDIO_PORT)
    expect("mDNS answers present", struct.unpack(">H", answer[6:8])[0] == 4)
    expect("mDNS carries service name", _name(SERVICE) in answer)
    expect("mDNS carries port", struct.pack(">H", AUDIO_PORT) in answer)

    client.close()
    audio_sock.close()
    receiver.running = False
    time.sleep(0.2)

    failed = 0
    for name, ok in results:
        sys.stdout.write("%s %s\n" % ("PASS" if ok else "FAIL", name))
        if not ok:
            failed += 1
    sys.stdout.write("\n%d/%d checks passed\n" % (len(results) - failed, len(results)))
    return 0 if failed == 0 else 1


def main(argv):
    parser = argparse.ArgumentParser(description="MoDi fake receiver")
    parser.add_argument("--bind", default="0.0.0.0", help="address to listen on")
    parser.add_argument("--no-mdns", action="store_true", help="do not advertise _modi._udp")
    parser.add_argument("--selftest", action="store_true", help="check this script against itself")
    args = parser.parse_args(argv)

    if args.selftest:
        return selftest()

    receiver = Receiver(args.bind, with_mdns=not args.no_mdns)
    try:
        receiver.run()
    except KeyboardInterrupt:
        log("")
        log("stopped: %d audio packets, %d bytes, %d sequence gaps, %d missing"
            % (receiver.audio_packets, receiver.audio_bytes,
               receiver.seq_errors, receiver.missing))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))