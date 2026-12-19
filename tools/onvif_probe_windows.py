#!/usr/bin/env python3
"""
Scan one local camera and test for ONVIF services and motion events.

Windows usage:
    py tools\\onvif_probe_windows.py --host 192.168.1.119
    py tools\\onvif_probe_windows.py --host 192.168.1.119 --user admin --password secret

The default scan checks every TCP port from 1 through 65535. This is intended
for a camera IP that the person running the script owns or is authorised to
test. It uses only Python's standard library.
"""

from __future__ import annotations

import argparse
import base64
import concurrent.futures
import hashlib
import getpass
import http.client
import re
import socket
import sys
import time
import uuid
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from urllib.parse import urlsplit

SOAP_ENV = "http://www.w3.org/2003/05/soap-envelope"
WSA = "http://www.w3.org/2005/08/addressing"
WSD = "http://schemas.xmlsoap.org/ws/2005/04/discovery"


def local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def soap(body: str) -> str:
    return (
        f'<s:Envelope xmlns:s="{SOAP_ENV}" '
        'xmlns:tds="http://www.onvif.org/ver10/device/wsdl" '
        'xmlns:tev="http://www.onvif.org/ver10/events/wsdl">'
        f"<s:Header/><s:Body>{body}</s:Body></s:Envelope>"
    )


@dataclass
class HttpResult:
    status: int
    headers: dict[str, str]
    body: str


def digest_header(challenge: str, user: str, password: str, method: str, uri: str) -> str:
    values = dict(re.findall(r'(\w+)=(".*?"|[^,]+)', challenge))
    values = {key: value.strip('"') for key, value in values.items()}
    realm = values["realm"]
    nonce = values["nonce"]
    qop = values.get("qop", "").split(",")[0].strip()
    opaque = values.get("opaque")
    cnonce = hashlib.md5(uuid.uuid4().hex.encode()).hexdigest()[:16]
    nc = "00000001"
    ha1 = hashlib.md5(f"{user}:{realm}:{password}".encode()).hexdigest()
    ha2 = hashlib.md5(f"{method}:{uri}".encode()).hexdigest()
    if qop:
        response = hashlib.md5(f"{ha1}:{nonce}:{nc}:{cnonce}:{qop}:{ha2}".encode()).hexdigest()
    else:
        response = hashlib.md5(f"{ha1}:{nonce}:{ha2}".encode()).hexdigest()
    fields = [f'username="{user}"', f'realm="{realm}"', f'nonce="{nonce}"',
              f'uri="{uri}"', f'response="{response}"']
    if opaque:
        fields.append(f'opaque="{opaque}"')
    if qop:
        fields.extend([f"qop={qop}", f"nc={nc}", f'cnonce="{cnonce}"'])
    return "Digest " + ", ".join(fields)


def http_post(url: str, body: str, action: str, user: str, password: str,
              timeout: float) -> HttpResult:
    parsed = urlsplit(url)
    if parsed.scheme not in ("http", "https") or not parsed.hostname:
        raise ValueError(f"Unsupported ONVIF URL {url}")
    path = parsed.path or "/"
    if parsed.query:
        path += "?" + parsed.query
    connection_class = http.client.HTTPSConnection if parsed.scheme == "https" else http.client.HTTPConnection
    headers = {
        "Content-Type": f'application/soap+xml; charset=utf-8; action="{action}"',
        "SOAPAction": action,
        "Connection": "close",
    }
    if user:
        token = base64.b64encode(f"{user}:{password}".encode()).decode()
        headers["Authorization"] = "Basic " + token

    def send(extra: dict[str, str] | None = None) -> HttpResult:
        connection = connection_class(parsed.hostname, parsed.port, timeout=timeout)
        try:
            connection.request("POST", path, body.encode(), headers | (extra or {}))
            response = connection.getresponse()
            data = response.read().decode("utf-8", "replace")
            return HttpResult(response.status, {k.lower(): v for k, v in response.getheaders()}, data)
        finally:
            connection.close()

    result = send()
    if result.status == 401 and user and "digest" in result.headers.get("www-authenticate", "").lower():
        result = send({"Authorization": digest_header(
            result.headers["www-authenticate"][7:].strip(), user, password, "POST", path
        )})
    return result


def port_open(host: str, port: int, timeout: float) -> int | None:
    try:
        with socket.create_connection((host, port), timeout):
            return port
    except (OSError, TimeoutError):
        return None


def scan_ports(host: str, timeout: float, workers: int) -> list[int]:
    print(f"Scanning TCP ports 1-65535 on {host} with {workers} workers...")
    started = time.monotonic()
    open_ports: list[int] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
        futures = [pool.submit(port_open, host, port, timeout) for port in range(1, 65536)]
        for index, future in enumerate(concurrent.futures.as_completed(futures), 1):
            port = future.result()
            if port is not None:
                open_ports.append(port)
                print(f"  Open TCP port {port}")
            if index % 5000 == 0:
                print(f"  Checked {index}/65535 ports...")
    open_ports.sort()
    print(f"Port scan complete in {time.monotonic() - started:.1f}s. Open ports: {open_ports or 'none'}")
    return open_ports


def ws_discovery(timeout: float) -> list[str]:
    message_id = "urn:uuid:" + str(uuid.uuid4())
    packet = (
        f'<?xml version="1.0" encoding="UTF-8"?>'
        f'<e:Envelope xmlns:e="{SOAP_ENV}" xmlns:w="{WSA}" '
        f'xmlns:d="{WSD}" xmlns:dn="http://www.onvif.org/ver10/network/wsdl">'
        f"<e:Header><w:MessageID>{message_id}</w:MessageID>"
        "<w:To>urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>"
        "<w:Action>http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action></e:Header>"
        "<e:Body><d:Probe><d:Types>dn:NetworkVideoTransmitter</d:Types></d:Probe></e:Body>"
        "</e:Envelope>"
    )
    found: list[str] = []
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
    try:
        sock.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 2)
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        sock.settimeout(timeout)
        sock.sendto(packet.encode(), ("239.255.255.250", 3702))
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            try:
                data, address = sock.recvfrom(65535)
            except socket.timeout:
                break
            text = data.decode("utf-8", "replace")
            matches = re.findall(r"<(?:[^:>]+:)?XAddrs>(.*?)</(?:[^:>]+:)?XAddrs>", text, re.I | re.S)
            for value in re.split(r"\s+", matches[0].strip()) if matches else []:
                if value not in found:
                    found.append(value)
                    print(f"WS-Discovery response from {address[0]}: {value}")
    finally:
        sock.close()
    return found


def probe_onvif(url: str, user: str, password: str, timeout: float) -> bool:
    print(f"Testing ONVIF device service {url}")
    body = "<tds:GetServices><tds:IncludeCapability>true</tds:IncludeCapability></tds:GetServices>"
    try:
        result = http_post(url, soap(body),
                           "http://www.onvif.org/ver10/device/wsdl/GetServices",
                           user, password, timeout)
    except (OSError, ValueError) as error:
        print(f"  Connection failed: {error}")
        return False
    print(f"  GetServices HTTP {result.status}")
    if result.status >= 400:
        print(f"  WWW-Authenticate: {result.headers.get('www-authenticate', '(none)')}")
        return False
    try:
        root = ET.fromstring(result.body)
    except ET.ParseError as error:
        print(f"  Response was not XML: {error}")
        return False
    xaddrs = [element.text.strip() for element in root.iter()
              if local_name(element.tag) == "XAddr" and element.text and element.text.strip()]
    for xaddr in dict.fromkeys(xaddrs):
        print(f"  Service: {xaddr}")
    events = next((value for value in xaddrs if "event" in value.lower()), None)
    if not events:
        print("  No Events service was advertised.")
        return True
    print(f"  Events service: {events}")
    properties = http_post(events, soap("<tev:GetEventProperties/>"),
                           "http://www.onvif.org/ver10/events/wsdl/EventPortType/GetEventProperties",
                           user, password, timeout)
    print(f"  GetEventProperties HTTP {properties.status}")
    if properties.status >= 400:
        return True
    try:
        property_root = ET.fromstring(properties.body)
        topics = [e.text.strip() for e in property_root.iter()
                  if local_name(e.tag) == "Topic" and e.text and e.text.strip()]
        print("  Event topics: " + (" | ".join(dict.fromkeys(topics)) if topics else "(none returned)"))
    except ET.ParseError:
        print("  Event properties response was not XML.")
    subscription = http_post(
        events,
        soap("<tev:CreatePullPointSubscription><tev:InitialTerminationTime>PT10M</tev:InitialTerminationTime></tev:CreatePullPointSubscription>"),
        "http://docs.oasis-open.org/wsn/bw-2/CreatePullPointSubscription",
        user, password, timeout,
    )
    print(f"  CreatePullPointSubscription HTTP {subscription.status}")
    if subscription.status >= 400:
        return True
    try:
        subscription_root = ET.fromstring(subscription.body)
        pull_url = next((e.text.strip() for e in subscription_root.iter()
                         if e.tag == f"{{{WSA}}}Address" and e.text and e.text.strip()), None)
    except ET.ParseError:
        pull_url = None
    if not pull_url:
        print("  Subscription response did not contain a PullPoint address.")
        return True
    print("  PullPoint created. Trigger motion during the next 20 seconds.")
    pull = http_post(
        pull_url,
        soap("<tev:PullMessages><tev:Timeout>PT20S</tev:Timeout><tev:MessageLimit>20</tev:MessageLimit></tev:PullMessages>"),
        "http://www.onvif.org/ver10/events/wsdl/PullPointSubscription/PullMessages",
        user, password, max(timeout, 25),
    )
    print(f"  PullMessages HTTP {pull.status}")
    try:
        pull_root = ET.fromstring(pull.body)
        messages = [e for e in pull_root.iter() if local_name(e.tag) == "NotificationMessage"]
        print(f"  ONVIF notifications received: {len(messages)}")
        for message in messages[:5]:
            print("   ", " ".join("".join(message.itertext()).split()))
    except ET.ParseError:
        print("  PullMessages response was not XML.")
    return True


def main() -> int:
    parser = argparse.ArgumentParser(description="Scan a V380 camera for ONVIF event support")
    parser.add_argument("--host", required=True, help="Local camera IPv4 address")
    parser.add_argument("--user", default="", help="ONVIF username")
    parser.add_argument("--password", default="", help="ONVIF password")
    parser.add_argument("--timeout", type=float, default=0.25, help="TCP connect timeout in seconds")
    parser.add_argument("--workers", type=int, default=256, help="Concurrent TCP scan workers")
    parser.add_argument("--skip-scan", action="store_true", help="Skip the full TCP scan")
    args = parser.parse_args()

    print("V380 ONVIF probe. Use only against a camera you own or are authorised to test.")
    if not args.user:
        args.user = input("ONVIF username (press Enter for anonymous): ").strip()
    if args.user and not args.password:
        args.password = getpass.getpass("ONVIF password: ")
    open_ports = [] if args.skip_scan else scan_ports(args.host, args.timeout, args.workers)
    print()
    print("WS-Discovery multicast probe...")
    discovered = ws_discovery(5)
    candidate_urls = set()
    for value in discovered:
        parsed = urlsplit(value)
        if parsed.hostname in (None, args.host):
            candidate_urls.add(value if "device_service" in parsed.path.lower()
                               else value.rstrip("/") + "/onvif/device_service")
    for port in open_ports:
        for path in ("/onvif/device_service", "/onvif/device_service/"):
            candidate_urls.add(f"http://{args.host}:{port}{path}")
    if not candidate_urls:
        print("No candidate ONVIF endpoints were found.")
        return 2
    print()
    print("ONVIF service probes...")
    successes = 0
    for url in sorted(candidate_urls):
        if probe_onvif(url, args.user, args.password, max(args.timeout, 2.0)):
            successes += 1
    print()
    print(f"Probe complete. Responsive ONVIF endpoints: {successes}")
    return 0 if successes else 2


if __name__ == "__main__":
    sys.exit(main())
