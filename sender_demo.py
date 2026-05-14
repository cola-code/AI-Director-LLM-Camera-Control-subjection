"""
sender_demo.py

A simple UDP sender for sending camera action JSON to Unity.

Unity side:
- listen on UDP port 5000
- parse incoming JSON
- enqueue the camera action
"""

import json
import socket
from typing import Any, Dict


UNITY_HOST = "127.0.0.1"
UNITY_PORT = 5000


def send_action(
    action: Dict[str, Any],
    host: str = UNITY_HOST,
    port: int = UNITY_PORT
) -> None:
    """
    Send a single camera action JSON to Unity through UDP.
    """
    payload = json.dumps(action, ensure_ascii=False).encode("utf-8")

    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.sendto(payload, (host, port))

    print(f"[SENT] {json.dumps(action, ensure_ascii=False)}")


if __name__ == "__main__":
    demo_action = {
        "MovementType": "Push",
        "SubjectName": "主角A",
        "Duration": 2.5,
        "Intensity": 0.6,
        "ApplyComposition": False,
        "LookAtOffsetY": 1.6
    }

    send_action(demo_action)
