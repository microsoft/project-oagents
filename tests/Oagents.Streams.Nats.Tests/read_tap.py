#!/usr/bin/env python3
"""Reads an Oagents journal tap from NATS JetStream, with nothing but Python's standard library.

Usage: read_tap.py <nats-url> <stream>

Prints each event in the tap, in the stream's order, as a line of JSON: what a projection, an archive or an analytics job
in any language reads. It speaks NATS's protocol itself, and asks JetStream's API for each message by its sequence.

Most events are in CloudEvents' structured JSON format; one that JSON can't carry is in CloudEvents' protobuf format, which
the message's Content-Type says, and one too large for NATS has no data, which the Oagents-Tap-Data-Omitted header says.
"""

import base64
import json
import socket
import sys
from urllib.parse import urlparse


PROTOBUF = "application/cloudevents+protobuf"


def read_headers(encoded):
    """Reads a message's headers, which JetStream's API gives in base64, as NATS writes them: a status line, then lines."""
    if not encoded:
        return {}
    lines = base64.b64decode(encoded).decode().split("\r\n")[1:]
    return {name.strip().lower(): value.strip() for name, _, value in (line.partition(":") for line in lines if line)}


def read_varint(data, position):
    value = shift = 0
    while True:
        byte = data[position]
        position += 1
        value |= (byte & 0x7F) << shift
        if not byte & 0x80:
            return value, position
        shift += 7


def read_protobuf_event(data):
    """Reads a CloudEvent in CloudEvents' protobuf format: its id, source and type, and its data, as text or base64."""
    fields, position = {}, 0
    while position < len(data):
        tag, position = read_varint(data, position)
        number, wire_type = tag >> 3, tag & 7
        if wire_type == 0:
            _, position = read_varint(data, position)
        elif wire_type == 1:
            position += 8
        elif wire_type == 5:
            position += 4
        elif wire_type == 2:
            length, position = read_varint(data, position)
            fields[number] = data[position:position + length]
            position += length
        else:
            raise ValueError(f"A CloudEvent has no field of wire type {wire_type}.")
    text, binary = fields.get(7), fields.get(6)
    return {
        "id": fields[1].decode(),
        "source": fields[2].decode(),
        "type": fields[4].decode(),
        "data": text.decode() if text is not None else base64.b64encode(binary).decode() if binary is not None else None,
    }


class Nats:
    """A connection to a NATS server, just enough to ask JetStream's API."""

    def __init__(self, url):
        address = urlparse(url)
        self.socket = socket.create_connection((address.hostname or "localhost", address.port or 4222), timeout=10)
        self.buffer = b""
        self.read_line()  # The server's INFO.
        self.socket.sendall(
            b'CONNECT {"verbose":false,"pedantic":false,"headers":true,"no_responders":true,"protocol":1}\r\n'
            b"SUB _INBOX.read-tap 1\r\n")

    def read_line(self):
        while b"\r\n" not in self.buffer:
            self.receive()
        line, self.buffer = self.buffer.split(b"\r\n", 1)
        return line.decode()

    def read_bytes(self, count):
        while len(self.buffer) < count + 2:
            self.receive()
        data, self.buffer = self.buffer[:count], self.buffer[count + 2:]
        return data

    def receive(self):
        chunk = self.socket.recv(65536)
        if not chunk:
            raise ConnectionError("NATS closed the connection")
        self.buffer += chunk

    def request(self, subject, payload):
        """Asks JetStream's API, and returns its answer, a JSON object."""
        body = json.dumps(payload).encode()
        self.socket.sendall(f"PUB {subject} _INBOX.read-tap {len(body)}\r\n".encode() + body + b"\r\n")
        while True:
            line = self.read_line()
            if line == "PING":
                self.socket.sendall(b"PONG\r\n")
            elif line.startswith("-ERR"):
                raise RuntimeError(line)
            elif line.startswith("MSG "):
                return json.loads(self.read_bytes(int(line.split()[-1])))
            elif line.startswith("HMSG "):
                # An answer in headers alone, such as when no stream answers.
                headers, total = (int(part) for part in line.split()[-2:])
                raise RuntimeError(self.read_bytes(total)[:headers].decode().strip())


def main():
    url, stream = sys.argv[1], sys.argv[2]
    nats = Nats(url)
    info = nats.request(f"$JS.API.STREAM.INFO.{stream}", {})
    if "error" in info:
        raise SystemExit(f"{stream}: {info['error']['description']}")

    for sequence in range(info["state"]["first_seq"], info["state"]["last_seq"] + 1):
        answer = nats.request(f"$JS.API.STREAM.MSG.GET.{stream}", {"seq": sequence})
        if "error" in answer:
            continue  # Gone, as when the stream's limits removed it.
        message = answer["message"]
        headers = read_headers(message.get("hdrs"))
        data = base64.b64decode(message.get("data", ""))
        protobuf = headers.get("content-type") == PROTOBUF
        event = read_protobuf_event(data) if protobuf else json.loads(data)
        print(json.dumps({
            "seq": sequence,
            "subject": message["subject"],
            "format": "protobuf" if protobuf else "json",
            "id": event["id"],
            "source": event["source"],
            "type": event["type"],
            "data": event.get("data"),
            "data_omitted": int(headers["oagents-tap-data-omitted"]) if "oagents-tap-data-omitted" in headers else None,
        }))


if __name__ == "__main__":
    main()
