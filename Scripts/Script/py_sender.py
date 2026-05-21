import json
import re
import socket
from dataclasses import dataclass
from typing import Any, Dict, List, Optional, Union

import requests

# ============================================================
# Network / Model Config
# ============================================================

OLLAMA_URL = "http://localhost:11434/api/chat"
OLLAMA_MODEL = "qwen2.5:7b"

UNITY_IP = "127.0.0.1"
UNITY_PORT = 5000

# Unity CameraQueueManager.ReceiveShotList supports:
# 1) a single JSON object
# 2) a JSON array of objects
# This sender defaults to sending one object per user command.
SEND_ARRAY_BY_DEFAULT = False


# ============================================================
# Unity Payload Contract
# Must match LlmCameraInstructionPayload in CameraQueueManager.cs
# ============================================================

MOVEMENT_TYPES = ["Push", "Pull", "PanTilt", "Track", "Follow", "Sink", "WhipPan"]

DEFAULT_PAYLOAD: Dict[str, Any] = {
    "MovementType": "Push",
    "SubjectName": "",
    "SubjectTag": "",
    "Priority": 0,
    "Duration": 1.0,
    "Intensity": 1.0,

    "ApplyComposition": False,
    "CompositionX": 0.5,
    "CompositionY": 0.5,
    "CompositionBlendDuration": 0.35,

    "DirectionX": 1.0,
    "DirectionY": 0.0,
    "UseLensPushPull": False,
    "FollowTightness": 0.65,
    "TransitionDuration": 0.25,

    "LookAtOffsetX": 0.0,
    "LookAtOffsetY": 1.5,
    "LookAtOffsetZ": 0.0,

    "KeepFollowAfterCompletion": True,
}


SYSTEM_PROMPT = f"""
你是一个专业的 Unity Cinemachine 虚拟摄影导演。
你的任务：把用户的自然语言运镜指令转换成 Unity 可直接解析的 JSON。
除了 JSON 以外，不允许输出任何解释、Markdown、代码块或多余文字。

【重要：Unity 接口契约】
Unity 端会用 Newtonsoft.Json 反序列化为 LlmCameraInstructionPayload。
因此你输出的 JSON 字段必须严格使用下面这些字段名：

{json.dumps(DEFAULT_PAYLOAD, ensure_ascii=False, indent=2)}

【MovementType 只能从以下枚举中选择】
{MOVEMENT_TYPES}

含义：
- Push：推镜头，镜头靠近主体
- Pull：拉镜头，镜头远离主体
- PanTilt：摇镜头 / 俯仰摇镜，不改变机位，主要改变屏幕构图
- Track：移镜头，平行横移或竖移
- Follow：跟拍，保持相对距离跟随主体
- Sink：升降镜头；Intensity 正数表示上升，负数表示下降
- WhipPan：甩镜头，快速转场或快速扫向新主体

【主体规则】
- 如果用户提到“主角A / A / 一号 / 主体A”，SubjectName 输出 "主角A"
- 如果用户提到“主角B / B / 二号 / 主体B”，SubjectName 输出 "主角B"
- 如果用户提到“全场 / 场馆 / 全景 / 环境”，SubjectName 输出 "全场"
- 如果用户没有明确主体，SubjectName 输出 ""，让 Unity 端回退到当前主体
- SubjectTag 默认输出 ""

【构图规则】
只要用户提出构图、位置、画面站位，就必须设置 ApplyComposition=true。
- 中心构图 / 居中 / 正中：CompositionX=0.5, CompositionY=0.5
- 左三分 / 主体靠左：CompositionX=0.33, CompositionY=0.5
- 右三分 / 主体靠右：CompositionX=0.66, CompositionY=0.5
- 偏上：CompositionY=0.62
- 偏下：CompositionY=0.38
如果没有构图要求：ApplyComposition=false, CompositionX=0.5, CompositionY=0.5

【DirectionX / DirectionY 规则】
Direction 是二维方向向量，Unity 端会归一化：
- 向右移动 / 向右摇 / 右甩：DirectionX=1, DirectionY=0
- 向左移动 / 向左摇 / 左甩：DirectionX=-1, DirectionY=0
- 向上移动 / 向上摇：DirectionX=0, DirectionY=1
- 向下移动 / 向下摇：DirectionX=0, DirectionY=-1
- 未说明方向：DirectionX=1, DirectionY=0

【参数范围建议】
- Duration：动作时长，普通镜头 1.5~4.0，甩镜头 0.35~0.8
- Intensity：动作强度，常用 0.6~1.5；大幅动作可到 2.0~2.5
- Priority：默认 0；用户说“立刻 / 紧急 / 打断”时设为 10
- CompositionBlendDuration：默认 0.35；慢慢调整构图可设为 0.6~1.0
- TransitionDuration：默认 0.25；WhipPan 可设为 0.1；慢镜头可设为 0.35~0.6
- FollowTightness：跟拍紧度，默认 0.65；稳定紧跟 0.8~0.95；松弛跟随 0.35~0.55
- LookAtOffsetY：默认 1.5，对准人物胸口/头部附近；全场可设 0.5

【特殊动作映射】
- “推近 / 靠近 / 强调 / 压迫感”：MovementType="Push"
- “拉远 / 展现环境 / 交代空间”：MovementType="Pull"
- “摇到 / 看向 / 环视 / 扫视”：MovementType="PanTilt"
- “横移 / 平移 / 跟着侧移”：MovementType="Track"
- “跟拍 / 跟随 / 保持主体”：MovementType="Follow"
- “升高 / 下降 / 俯瞰 / 抬升”：MovementType="Sink"
- “快速切 / 甩过去 / whip”：MovementType="WhipPan"

【UseLensPushPull 规则】
默认 UseLensPushPull=false，表示真实移动机位。
只有用户明确说“变焦 / zoom / 镜头焦距推拉 / 不移动机位”时才设为 true。

【KeepFollowAfterCompletion 规则】
Follow 动作默认 true。
如果用户说“只跟一小段 / 跟一下就停”，设为 false。

【输出格式】
默认输出单个 JSON object。
如果用户明确要求“一组镜头 / 连续镜头 / shot list / 三段运镜”，输出 JSON array。
不要输出注释。
"""


@dataclass
class SendResult:
    ok: bool
    payload_text: str
    error: Optional[str] = None


def clamp_float(value: Any, min_value: float, max_value: float, fallback: float) -> float:
    try:
        number = float(value)
    except (TypeError, ValueError):
        return fallback
    return max(min_value, min(max_value, number))


def as_bool(value: Any, fallback: bool) -> bool:
    if isinstance(value, bool):
        return value
    if isinstance(value, str):
        lowered = value.strip().lower()
        if lowered in {"true", "1", "yes", "y", "是", "开", "开启"}:
            return True
        if lowered in {"false", "0", "no", "n", "否", "关", "关闭"}:
            return False
    return fallback


def normalize_movement_type(raw: Any) -> str:
    if raw is None:
        return "Push"

    token = str(raw).strip().lower()
    token = token.replace("_", "").replace("-", "").replace(" ", "")

    mapping = {
        "推": "Push",
        "push": "Push",
        "dollyin": "Push",
        "dolly": "Push",

        "拉": "Pull",
        "pull": "Pull",
        "dollyout": "Pull",

        "摇": "PanTilt",
        "pan": "PanTilt",
        "tilt": "PanTilt",
        "pantilt": "PanTilt",

        "移": "Track",
        "track": "Track",
        "truck": "Track",
        "move": "Track",

        "跟": "Follow",
        "follow": "Follow",
        "followshot": "Follow",

        "降": "Sink",
        "升": "Sink",
        "升降": "Sink",
        "sink": "Sink",
        "crane": "Sink",
        "pedestal": "Sink",
        "rise": "Sink",

        "甩": "WhipPan",
        "whip": "WhipPan",
        "whippan": "WhipPan",
    }
    return mapping.get(token, "Push")


def normalize_payload(payload: Dict[str, Any]) -> Dict[str, Any]:
    """
    Make the LLM output safe for Unity:
    - Fill all missing fields
    - Clamp fields that Unity expects to be normalized
    - Keep exact C# field names
    """
    normalized = dict(DEFAULT_PAYLOAD)
    normalized.update(payload)

    normalized["MovementType"] = normalize_movement_type(normalized.get("MovementType"))
    normalized["SubjectName"] = str(normalized.get("SubjectName") or "")
    normalized["SubjectTag"] = str(normalized.get("SubjectTag") or "")

    try:
        normalized["Priority"] = int(normalized.get("Priority", 0))
    except (TypeError, ValueError):
        normalized["Priority"] = 0

    normalized["Duration"] = clamp_float(normalized.get("Duration"), 0.01, 30.0, 1.0)
    normalized["Intensity"] = clamp_float(normalized.get("Intensity"), -5.0, 5.0, 1.0)

    normalized["ApplyComposition"] = as_bool(normalized.get("ApplyComposition"), False)
    normalized["CompositionX"] = clamp_float(normalized.get("CompositionX"), 0.0, 1.0, 0.5)
    normalized["CompositionY"] = clamp_float(normalized.get("CompositionY"), 0.0, 1.0, 0.5)
    normalized["CompositionBlendDuration"] = clamp_float(normalized.get("CompositionBlendDuration"), 0.0, 10.0, 0.35)

    normalized["DirectionX"] = clamp_float(normalized.get("DirectionX"), -1.0, 1.0, 1.0)
    normalized["DirectionY"] = clamp_float(normalized.get("DirectionY"), -1.0, 1.0, 0.0)

    # Avoid zero direction for movement types that use Direction.
    if abs(normalized["DirectionX"]) < 1e-6 and abs(normalized["DirectionY"]) < 1e-6:
        normalized["DirectionX"] = 1.0
        normalized["DirectionY"] = 0.0

    normalized["UseLensPushPull"] = as_bool(normalized.get("UseLensPushPull"), False)
    normalized["FollowTightness"] = clamp_float(normalized.get("FollowTightness"), 0.0, 1.0, 0.65)
    normalized["TransitionDuration"] = clamp_float(normalized.get("TransitionDuration"), 0.0, 10.0, 0.25)

    normalized["LookAtOffsetX"] = clamp_float(normalized.get("LookAtOffsetX"), -10.0, 10.0, 0.0)
    normalized["LookAtOffsetY"] = clamp_float(normalized.get("LookAtOffsetY"), -10.0, 10.0, 1.5)
    normalized["LookAtOffsetZ"] = clamp_float(normalized.get("LookAtOffsetZ"), -10.0, 10.0, 0.0)

    normalized["KeepFollowAfterCompletion"] = as_bool(
        normalized.get("KeepFollowAfterCompletion"),
        True,
    )

    # Keep key order identical to DEFAULT_PAYLOAD for easier debugging in Unity Console.
    return {key: normalized[key] for key in DEFAULT_PAYLOAD.keys()}


def extract_json(text: str) -> Union[Dict[str, Any], List[Dict[str, Any]]]:
    """
    Ollama format=json is usually clean, but some local models may still wrap
    JSON with extra text. This tries strict parse first, then extracts the
    first object/array block.
    """
    text = text.strip()

    try:
        parsed = json.loads(text)
        return parsed
    except json.JSONDecodeError:
        pass

    # Remove Markdown code fences if the model disobeys.
    text = re.sub(r"^```(?:json)?", "", text, flags=re.IGNORECASE).strip()
    text = re.sub(r"```$", "", text).strip()

    # Try again after fence removal.
    try:
        return json.loads(text)
    except json.JSONDecodeError:
        pass

    # Last-resort extraction.
    first_obj = text.find("{")
    first_arr = text.find("[")
    starts = [idx for idx in [first_obj, first_arr] if idx != -1]
    if not starts:
        raise ValueError(f"No JSON object or array found in model output: {text}")

    start = min(starts)
    end_char = "}" if text[start] == "{" else "]"
    end = text.rfind(end_char)
    if end == -1 or end <= start:
        raise ValueError(f"Could not locate complete JSON block in model output: {text}")

    return json.loads(text[start:end + 1])


def build_payload(command: str) -> Union[Dict[str, Any], List[Dict[str, Any]]]:
    request_payload = {
        "model": OLLAMA_MODEL,
        "messages": [
            {"role": "system", "content": SYSTEM_PROMPT},
            {"role": "user", "content": command},
        ],
        "stream": False,
        "format": "json",
    }

    response = requests.post(OLLAMA_URL, json=request_payload, timeout=60)
    response.raise_for_status()

    content = response.json()["message"]["content"]
    parsed = extract_json(content)

    if isinstance(parsed, list):
        return [normalize_payload(item) for item in parsed if isinstance(item, dict)]

    if isinstance(parsed, dict):
        return normalize_payload(parsed)

    raise ValueError(f"Model output must be a JSON object or array, got: {type(parsed).__name__}")


def send_to_unity(payload: Union[Dict[str, Any], List[Dict[str, Any]]]) -> SendResult:
    if isinstance(payload, list):
        payload_text = json.dumps(payload, ensure_ascii=False)
    else:
        if SEND_ARRAY_BY_DEFAULT:
            payload_text = json.dumps([payload], ensure_ascii=False)
        else:
            payload_text = json.dumps(payload, ensure_ascii=False)

    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp_socket:
            udp_socket.sendto(payload_text.encode("utf-8"), (UNITY_IP, UNITY_PORT))
        return SendResult(ok=True, payload_text=payload_text)
    except OSError as exc:
        return SendResult(ok=False, payload_text=payload_text, error=str(exc))


def generate_and_send(command: str) -> None:
    print(f"\n🧠 正在生成 Unity 运镜 Payload: {command}")

    try:
        payload = build_payload(command)
        result = send_to_unity(payload)

        pretty = json.dumps(payload, ensure_ascii=False, indent=2)
        print("✅ 已生成 Payload:")
        print(pretty)

        if result.ok:
            print(f"📡 已通过 UDP 发送到 Unity: {UNITY_IP}:{UNITY_PORT}")
        else:
            print(f"❌ UDP 发送失败: {result.error}")

    except requests.RequestException as exc:
        print(f"❌ Ollama 请求失败: {exc}")
    except (KeyError, ValueError, json.JSONDecodeError) as exc:
        print(f"❌ JSON 生成/解析失败: {exc}")
    except Exception as exc:
        print(f"❌ 未预期错误: {exc}")


def print_help() -> None:
    print("""
🎬 Unity LLM Camera PySender 已启动

输入自然语言即可发送运镜，例如：
  推近主角A，中心构图，2秒
  甩镜头切到主角B，向右甩，0.5秒
  左三分构图跟拍主角B，紧一点，持续3秒
  升高俯瞰全场，慢一点，4秒
  先推近主角A，再甩到主角B，然后左三分跟拍B

命令：
  exit / quit  退出
  help         查看帮助
""")


if __name__ == "__main__":
    print_help()

    while True:
        user_input = input("\n👉 运镜指令: ").strip()

        if not user_input:
            continue

        if user_input.lower() in {"exit", "quit", "q"}:
            print("👋 已退出 PySender")
            break

        if user_input.lower() in {"help", "h", "?"}:
            print_help()
            continue

        generate_and_send(user_input)
