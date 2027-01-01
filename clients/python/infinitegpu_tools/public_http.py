"""Outbound HTTPS limited to the configured public host, with a pinned address per request."""
from __future__ import annotations

import asyncio
import ipaddress
import socket
from html.parser import HTMLParser
from urllib.parse import urlsplit

import httpx2


def public(address: str) -> bool:
    ip = ipaddress.ip_address(address)
    if ip.version == 6:
        if ip.ipv4_mapped:
            return public(str(ip.ipv4_mapped))
        if (ip not in ipaddress.ip_network("2000::/3") or ip.sixtofour or ip.teredo or ip.scope_id
                or ip in ipaddress.ip_network("3fff::/20")):
            return False
    return ip.is_global and not ip.is_multicast and not ip.is_reserved


def endpoint(url: str) -> str:
    parsed = urlsplit(url)
    if (len(url) > 2048 or parsed.scheme != "https" or not parsed.hostname or parsed.port not in (443, None)
            or parsed.username is not None or parsed.fragment or "\\" in url or "@" in url or
            any(ord(c) < 33 for c in url)):
        raise ValueError("A public HTTPS endpoint without credentials is required")
    try:
        ipaddress.ip_address(parsed.hostname)
    except ValueError:
        pass
    else:
        if not public(parsed.hostname):
            raise ValueError("Public addresses only")
    return httpx2.URL(url).raw_host.decode("ascii")


class _Limited(httpx2.AsyncByteStream):
    def __init__(self, stream):
        self.stream = stream

    async def __aiter__(self):
        remaining = 524288
        async for part in self.stream:
            remaining -= len(part)
            if remaining < 0:
                raise ValueError("Response exceeds the 512 KiB limit")
            yield part

    async def aclose(self):
        await self.stream.aclose()


class PublicTransport(httpx2.AsyncHTTPTransport):
    def __init__(self, url: str):
        self.host = endpoint(url)
        super().__init__(trust_env=False, retries=0, limits=httpx2.Limits(max_connections=4))

    async def handle_async_request(self, request):
        if endpoint(str(request.url)) != self.host:
            raise ValueError("The configured origin changed")
        rows = await asyncio.get_running_loop().getaddrinfo(self.host, 443, type=socket.SOCK_STREAM)
        if not rows or any(not public(entry[4][0]) for entry in rows):
            raise ValueError("Public addresses only")
        original = request.url
        request.headers.pop("cookie", None)
        request.headers["accept-encoding"] = "identity"
        request.headers["host"] = f"[{self.host}]" if ":" in self.host else self.host
        request.extensions["sni_hostname"] = self.host
        # The transport uses the selected literal. TLS and HTTP still verify the original host.
        request.url = original.copy_with(host=rows[0][4][0])
        try:
            response = await super().handle_async_request(request)
        finally:
            request.url = original
        if response.headers.get("content-encoding", "identity").lower() != "identity":
            await response.aclose()
            raise ValueError("Compressed content was not requested")
        response.stream = _Limited(response.stream)
        return response


def client(url: str, headers=None):
    return httpx2.AsyncClient(transport=PublicTransport(url), headers=headers,
                              trust_env=False, follow_redirects=False, timeout=20)


class Page(HTMLParser):
    def __init__(self):
        super().__init__()
        self.skip = 0
        self.title = False
        self.heading = []
        self.text = []

    def handle_starttag(self, tag, attrs):
        if tag in {"script", "style", "noscript", "svg", "template", "iframe"}:
            self.skip += 1
        if tag == "title":
            self.title = True

    def handle_endtag(self, tag):
        if tag in {"script", "style", "noscript", "svg", "template", "iframe"}:
            self.skip = max(0, self.skip - 1)
        if tag == "title":
            self.title = False

    def handle_data(self, data):
        if not self.skip:
            (self.heading if self.title else self.text).append(data)


async def read(values: dict) -> dict:
    url = values["url"]
    async with client(url) as http:
        result = await http.get(url, headers={"accept": "text/plain, text/html"})
        result.raise_for_status()
        kind = result.headers.get("content-type", "").split(";")[0].strip().lower()
        if kind == "text/html":
            page = Page()
            page.feed(result.text)
            page.close()
            title, text = " ".join(page.heading)[:160], " ".join(page.text)
        elif kind == "text/plain":
            title, text = "", result.text
        else:
            raise ValueError("A text page is required")
        return {"source": url, "title": title, "text": " ".join(text.split())}
