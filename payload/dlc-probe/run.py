#!/usr/bin/env python3
"""run.py <ip> <title id>: DLC nào thật sự tới được game. Dựng dlc_probe, gửi tới trình nạp (9021), in câu trả lời, rồi đóng game qua helper (9145).

Game phải là gói đã cài và không có game nào đang chạy. Cần PS5_PAYLOAD_SDK. Chỉ chạy trên máy của mình: game sẽ mở lên vài giây trên màn hình."""
import os
import pathlib
import socket
import subprocess
import sys
import tempfile

HERE = pathlib.Path(__file__).resolve().parent


def ask(ip, line):
    with socket.create_connection((ip, 9145), 8) as link:
        link.sendall((line + "\n").encode())
        link.settimeout(20)
        reply = b""
        while part := link.recv(65536):
            reply += part
    return reply.decode("utf-8", "replace")


def main():
    ip, title = sys.argv[1], sys.argv[2].upper()
    if "running=\t" not in ask(ip, "INFO"):
        sys.exit("a game is running, or the helper did not say")
    sdk = pathlib.Path(os.environ.get("PS5_PAYLOAD_SDK", "~/ps5-payload-sdk")).expanduser()
    with tempfile.TemporaryDirectory() as folder:
        elf = pathlib.Path(folder, "dlc_probe.elf")
        subprocess.run([sdk / "bin/prospero-clang", "-Wall", "-O1", f'-DTITLE="{title}"', "-o", elf, HERE / "dlc_probe.c", HERE / "pt.c", "-lSceSystemService", "-lSceUserService", "-lkernel_sys", "-lpthread"], check=True)
        program = elf.read_bytes()
    # Không bao giờ mở cổng 9021 mà không gửi một ELF: trình nạp chỉ nhận một kết nối một lúc.
    with socket.create_connection((ip, 9021), 8) as link:
        link.sendall(program)
        link.shutdown(socket.SHUT_WR)
        link.settimeout(90)
        try:
            while part := link.recv(65536):
                sys.stdout.write(part.decode("utf-8", "replace"))
        except socket.timeout:
            print("no answer")
    ask(ip, "CLOSE")


main()
