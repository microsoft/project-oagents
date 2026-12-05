#!/usr/bin/env python3
"""Watches Oagents' ephemeral topics on core NATS, with nothing but Python's standard library.

Usage: watch_ephemeral.py <nats-url> <subject> <count>

Subscribes to the subject, such as oagents.prod.ephemeral.com.contoso.> for an organization's ephemeral topics, prints
"ready" once NATS has the subscription, and then each of the next <count> events as a line of JSON: what a dashboard or a
bridge in any language reads. Nothing keeps ephemeral events, so it gets those published once it's ready.

Events are in CloudEvents' structured JSON format; one that JSON can't carry is in CloudEvents' protobuf format, which the
message's Content-Type says.
"""

import json
import sys

from read_tap import PROTOBUF, Nats, read_protobuf_event


def read_message_headers(block):
    """Reads a message's headers, as NATS writes them: a status line, then lines."""
    lines = block.decode().split("\r\n")[1:]
    return {name.strip().lower(): value.strip() for name, _, value in (line.partition(":") for line in lines if line)}


def main():
    url, subject, count = sys.argv[1], sys.argv[2], int(sys.argv[3])
    nats = Nats(url)
    nats.socket.settimeout(60)
    nats.socket.sendall(f"SUB {subject} 2\r\nPING\r\n".encode())

    # NATS takes a connection's commands in order, so once it answers the ping, it has the subscription.
    while nats.read_line() != "PONG":
        pass
    print("ready", flush=True)

    seen = 0
    while seen < count:
        line = nats.read_line()
        if line == "PING":
            nats.socket.sendall(b"PONG\r\n")
        elif line.startswith("-ERR"):
            raise RuntimeError(line)
        elif line.startswith("HMSG "):
            parts = line.split()
            headers_size, total = int(parts[-2]), int(parts[-1])
            message = nats.read_bytes(total)
            headers = read_message_headers(message[:headers_size])
            data = message[headers_size:]
            protobuf = headers.get("content-type") == PROTOBUF
            event = read_protobuf_event(data) if protobuf else json.loads(data)
            print(json.dumps({
                "subject": parts[1],
                "format": "protobuf" if protobuf else "json",
                "id": event["id"],
                "source": event["source"],
                "type": event["type"],
                "subject_attribute": event.get("subject"),
                "data": event.get("data"),
            }), flush=True)
            seen += 1


if __name__ == "__main__":
    main()
