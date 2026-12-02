#!/usr/bin/env python3
"""Telegram to Wake-on-LAN relay for an always-on device on the local network."""

import argparse
import ipaddress
import json
import os
import re
import socket
import sys
import time
import urllib.error
import urllib.request


class TelegramError(Exception):
    pass


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class Telegram:
    def __init__(self, token):
        self.endpoint = "https://api.telegram.org/bot" + token + "/"
        self.client = urllib.request.build_opener(NoRedirect())

    def call(self, method, **data):
        request = urllib.request.Request(
            self.endpoint + method,
            data=json.dumps(data).encode("utf-8"),
            headers={"Content-Type": "application/json"},
        )
        try:
            with self.client.open(request, timeout=35) as response:
                body = json.loads(response.read(1024 * 1024))
        except urllib.error.HTTPError as error:
            raise TelegramError(f"Telegram HTTP {error.code}") from None
        except (OSError, ValueError):
            raise TelegramError("Telegram недоступен") from None
        if not body.get("ok"):
            raise TelegramError("Telegram отклонил запрос")
        return body["result"]


def magic_packet(mac):
    normal = re.sub(r"[:-]", "", mac)
    if not re.fullmatch(r"[a-fA-F0-9]{12}", normal):
        raise ValueError("Укажи MAC-адрес, например 00:11:22:33:44:55.")
    address = bytes.fromhex(normal)
    if address == bytes(6) or address[0] & 1:
        raise ValueError("Требуется MAC-адрес сетевого адаптера ПК.")
    return b"\xff" * 6 + address * 16


def send_packet(packet, address, port):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sender:
        sender.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        sender.sendto(packet, (address, port))


def authorized_command(update, owner):
    message = update.get("message", {})
    chat = message.get("chat", {})
    if (
        chat.get("type") != "private"
        or chat.get("id") != owner
        or message.get("from", {}).get("id") != owner
    ):
        return None
    text = message.get("text", "").strip()
    return text if text in {"/wake", "/start", "/help"} else None


def run(bot, owner, packet, address, port):
    offset = None
    last_wake = float("-inf")
    while True:
        try:
            if offset is None:
                # Discard commands that were queued while the relay was offline.
                recent = bot.call("getUpdates", offset=-1, timeout=0, allowed_updates=["message"])
                offset = recent[-1]["update_id"] + 1 if recent else 0
            updates = bot.call(
                "getUpdates", offset=offset, timeout=25, limit=50, allowed_updates=["message"]
            )
            for update in updates:
                offset = update["update_id"] + 1
                command = authorized_command(update, owner)
                if command == "/wake":
                    if time.monotonic() - last_wake < 15:
                        continue
                    try:
                        send_packet(packet, address, port)
                        last_wake = time.monotonic()
                        reply = "Сигнал отправлен. Когда ПК появится в ChatGPT Remote, отправь запрос."
                    except OSError:
                        reply = "Не удалось отправить сигнал. Проверь локальную сеть устройства с реле."
                    bot.call("sendMessage", chat_id=owner, text=reply)
                elif command in {"/start", "/help"}:
                    bot.call(
                        "sendMessage", chat_id=owner,
                        text="/wake — отправить сигнал пробуждения ПК. Затем открой ChatGPT Remote.",
                    )
        except TelegramError as error:
            print(str(error), file=sys.stderr, flush=True)
            time.sleep(8)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mac", required=True, help="MAC сетевого адаптера спящего ПК")
    parser.add_argument("--broadcast", default="255.255.255.255", help="IPv4-адрес рассылки в локальной сети")
    parser.add_argument("--port", type=int, default=9)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check-config", action="store_true", help="проверить параметры без сети")
    mode.add_argument("--send-once", action="store_true", help="отправить пробный пакет без Telegram")
    args = parser.parse_args()
    try:
        packet = magic_packet(args.mac)
        address = str(ipaddress.IPv4Address(args.broadcast))
        if not 1 <= args.port <= 65535:
            raise ValueError("Порт должен быть от 1 до 65535.")
        if args.send_once:
            send_packet(packet, address, args.port)
            print("Сигнал отправлен.")
            return
        token = os.environ.get("CODEX_WAKE_BOT_TOKEN", "")
        owner = os.environ.get("CODEX_WAKE_USER_ID", "")
        if not re.fullmatch(r"[0-9]{5,20}:[A-Za-z0-9_-]{20,100}", token):
            raise ValueError("Укажи токен BotFather в CODEX_WAKE_BOT_TOKEN.")
        if not re.fullmatch(r"[0-9]{1,16}", owner) or not 0 < int(owner) < 2**52:
            raise ValueError("Укажи числовой User ID в CODEX_WAKE_USER_ID.")
    except (ValueError, OSError) as error:
        parser.error(str(error))
    if args.check_config:
        print("Параметры корректны. Сетевые запросы не выполнялись.")
        return
    try:
        run(Telegram(token), int(owner), packet, address, args.port)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
