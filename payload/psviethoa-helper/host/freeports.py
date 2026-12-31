"""Cổng trống cho máy giả lập trong các bài test: nhiều lượt test chạy cùng lúc trên một máy không giành nhau một dải cố định.

Dải nằm dưới dải cổng hệ điều hành tự cấp cho kết nối đi ra (Linux từ 32768, macOS từ 49152). SPDX-License-Identifier: GPL-3.0-or-later"""
import collections,random,socket


def free_ports(count=3, first=20200, last=29999):
    """Lần lượt trả về cổng đầu của một dãy `count` cổng liền nhau đang trống. Bốn trăm dãy vừa cấp không được cấp lại, cũ hơn thì được: gọi bao nhiêu lần cũng có cổng."""
    recent = collections.deque(maxlen=400)
    pick = random.SystemRandom()
    while True:
        port = pick.randrange(first, last - count + 2)
        if any(abs(port - other) < count for other in recent):
            continue
        sockets = []
        try:
            for number in range(port, port + count):
                sockets.append(socket.socket())
                sockets[-1].bind(('0.0.0.0', number))
        except OSError:
            continue
        finally:
            for item in sockets:
                item.close()
        recent.append(port)
        yield port
