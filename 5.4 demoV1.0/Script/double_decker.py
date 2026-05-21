import json
import re
import socket
from dataclasses import dataclass
from typing import Any, Dict, List, Optional, Tuple, Union

import requests


# ============================================================
# Network / Model Config
# ============================================================

OLLAMA_URL = "http://localhost:11434/api/chat"
OLLAMA_MODEL = "qwen2.5:7b"

UNITY_IP = "127.0.0.1"
UNITY_PORT = 5000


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
    if isinstance(value, (int, float)):
        return bool(value)
    return fallback


def normalize_movement_type(raw: Any) -> str:
    if raw is None:
        return "Push"

    token = str(raw).strip().lower()
    token = token.replace("_", "").replace("-", "").replace(" ", "")

    mapping = {
        "推": "Push",
        "推近": "Push",
        "靠近": "Push",
        "推进": "Push",
        "push": "Push",
        "dollyin": "Push",
        "dolly": "Push",
        "close": "Push",
        "closeup": "Push",
        "suspense": "Push",
        "suspensepreset": "Push",

        "拉": "Pull",
        "拉远": "Pull",
        "后退": "Pull",
        "全景": "Pull",
        "wideshot": "Pull",
        "wide": "Pull",
        "pull": "Pull",
        "dollyout": "Pull",

        "摇": "PanTilt",
        "摇镜": "PanTilt",
        "pan": "PanTilt",
        "tilt": "PanTilt",
        "pantilt": "PanTilt",

        "移": "Track",
        "横移": "Track",
        "平移": "Track",
        "track": "Track",
        "truck": "Track",
        "move": "Track",

        "跟": "Follow",
        "跟拍": "Follow",
        "跟随": "Follow",
        "follow": "Follow",
        "followshot": "Follow",

        "升": "Sink",
        "降": "Sink",
        "升降": "Sink",
        "sink": "Sink",
        "crane": "Sink",
        "pedestal": "Sink",
        "rise": "Sink",

        "甩": "WhipPan",
        "whip": "WhipPan",
        "whippan": "WhipPan",
    }
    if token in MOVEMENT_TYPES:
        return token
    return mapping.get(token, "Push")


def normalize_payload(payload: Dict[str, Any]) -> Dict[str, Any]:
    """
    Make model/rule output safe for Unity:
    - Fill missing fields from DEFAULT_PAYLOAD
    - Clamp fields Unity expects to be bounded
    - Drop every field not present in DEFAULT_PAYLOAD
    """
    if not isinstance(payload, dict):
        raise TypeError(f"Payload must be a dict, got {type(payload).__name__}")

    normalized = dict(DEFAULT_PAYLOAD)
    for key in DEFAULT_PAYLOAD:
        if key in payload:
            normalized[key] = payload[key]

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
    normalized["CompositionBlendDuration"] = clamp_float(
        normalized.get("CompositionBlendDuration"),
        0.0,
        10.0,
        0.35,
    )

    normalized["DirectionX"] = clamp_float(normalized.get("DirectionX"), -1.0, 1.0, 1.0)
    normalized["DirectionY"] = clamp_float(normalized.get("DirectionY"), -1.0, 1.0, 0.0)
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

    return {key: normalized[key] for key in DEFAULT_PAYLOAD}


def extract_json(text: str) -> Union[Dict[str, Any], List[Any]]:
    """
    Ollama format=json is usually clean, but local models may still wrap JSON
    with extra text. Try strict parse first, then extract the first balanced
    object/array block.
    """
    text = text.strip()

    try:
        return json.loads(text)
    except json.JSONDecodeError:
        pass

    text = re.sub(r"^```(?:json)?", "", text, flags=re.IGNORECASE).strip()
    text = re.sub(r"```$", "", text).strip()

    try:
        return json.loads(text)
    except json.JSONDecodeError:
        pass

    start_candidates = [idx for idx in (text.find("{"), text.find("[")) if idx != -1]
    if not start_candidates:
        raise ValueError(f"No JSON object or array found in model output: {text}")

    start = min(start_candidates)
    opening = text[start]
    closing = "}" if opening == "{" else "]"
    depth = 0
    in_string = False
    escaped = False

    for idx in range(start, len(text)):
        char = text[idx]
        if in_string:
            if escaped:
                escaped = False
            elif char == "\\":
                escaped = True
            elif char == '"':
                in_string = False
            continue

        if char == '"':
            in_string = True
        elif char == opening:
            depth += 1
        elif char == closing:
            depth -= 1
            if depth == 0:
                return json.loads(text[start:idx + 1])

    raise ValueError(f"Could not locate complete JSON block in model output: {text}")


def send_to_unity(payload: Union[Dict[str, Any], List[Dict[str, Any]]]) -> SendResult:
    payload_text = json.dumps(payload, ensure_ascii=False)
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp_socket:
            udp_socket.sendto(payload_text.encode("utf-8"), (UNITY_IP, UNITY_PORT))
        return SendResult(ok=True, payload_text=payload_text)
    except OSError as exc:
        return SendResult(ok=False, payload_text=payload_text, error=str(exc))


def make_payload(**kwargs: Any) -> Dict[str, Any]:
    payload = dict(DEFAULT_PAYLOAD)
    payload.update(kwargs)
    return normalize_payload(payload)


# ============================================================
# Rule Layer
# ============================================================

SEQUENCE_SPLIT_RE = re.compile(r"(?:先|然后|再|接着|最后|之后|，|,)")
HIGH_LEVEL_LLM_HINT_RE = re.compile(r"(拍得|表现|开场|不安|氛围|情绪|感觉|一样|更有)")


def split_sequence_clauses(command: str) -> List[str]:
    clauses = []
    for clause in SEQUENCE_SPLIT_RE.split(command):
        cleaned = clause.strip()
        cleaned = cleaned.strip("。；;、 \t\r\n")
        if cleaned:
            clauses.append(cleaned)
    return clauses


def _contains_any(text: str, keywords: List[str]) -> bool:
    return any(keyword in text for keyword in keywords)


def _has_subject_b(text: str) -> bool:
    return bool(re.search(r"(主角B|主体B|二号|(?<![A-Za-z0-9])B(?![A-Za-z0-9]))", text, re.IGNORECASE))


def _has_scene_subject(text: str) -> bool:
    return _contains_any(text, ["全场", "全景", "环境", "场馆"])


def _resolve_subject(text: str, default: str = "主角A") -> str:
    if _has_subject_b(text):
        return "主角B"
    if _has_scene_subject(text):
        return "全场"
    return default


class RuleBasedPlanner:
    def try_plan(self, command: str) -> Optional[List[Dict[str, Any]]]:
        if HIGH_LEVEL_LLM_HINT_RE.search(command):
            return None

        clauses = split_sequence_clauses(command)
        payloads: List[Dict[str, Any]] = []

        for clause in clauses:
            payload = self.parse_clause(clause)
            if payload is not None:
                payloads.append(payload)

        if len(payloads) >= 2:
            return payloads
        return None

    def parse_clause(self, clause: str) -> Optional[Dict[str, Any]]:
        text = clause.strip()
        if not text:
            return None

        if _contains_any(text, ["甩", "快速切", "whip", "Whip"]):
            return make_payload(
                MovementType="WhipPan",
                SubjectName=_resolve_subject(text),
                Duration=0.6,
                Intensity=0.7,
                DirectionX=1,
                DirectionY=0,
                TransitionDuration=0.1,
            )

        if _contains_any(text, ["全景", "全场", "环境", "交代空间", "场馆"]):
            subject = "主角B" if _has_subject_b(text) else "全场"
            return make_payload(
                MovementType="Pull",
                SubjectName=subject,
                Duration=3.0,
                Intensity=0.7,
                ApplyComposition=False,
                LookAtOffsetY=0.8,
                TransitionDuration=0.35,
            )

        if _contains_any(text, ["悬疑", "紧张", "压迫", "特写", "近景"]):
            return make_payload(
                MovementType="Push",
                SubjectName=_resolve_subject(text),
                Duration=2.0,
                Intensity=0.35,
                ApplyComposition=True,
                CompositionX=0.5,
                CompositionY=0.5,
                CompositionBlendDuration=0.45,
                LookAtOffsetY=1.75,
                TransitionDuration=0.25,
            )

        if _contains_any(text, ["推近", "靠近", "推进", "强调主角"]):
            return make_payload(
                MovementType="Push",
                SubjectName=_resolve_subject(text),
                Duration=3.0,
                Intensity=0.5,
                ApplyComposition=False,
                LookAtOffsetY=1.6,
                TransitionDuration=0.35,
            )

        if _contains_any(text, ["拉远", "后退"]):
            return make_payload(
                MovementType="Pull",
                SubjectName=_resolve_subject(text),
                Duration=2.8,
                Intensity=0.5,
                ApplyComposition=False,
                LookAtOffsetY=1.6,
                TransitionDuration=0.35,
            )

        if _contains_any(text, ["下降", "低角度", "仰拍"]):
            return make_payload(
                MovementType="Sink",
                SubjectName=_resolve_subject(text),
                Duration=2.5,
                Intensity=-0.2,
                ApplyComposition=True,
                CompositionX=0.5,
                CompositionY=0.55,
                CompositionBlendDuration=0.45,
                LookAtOffsetY=1.8,
                TransitionDuration=0.3,
            )

        if _contains_any(text, ["升高", "俯视", "俯瞰", "抬高"]):
            return make_payload(
                MovementType="Sink",
                SubjectName=_resolve_subject(text),
                Duration=2.5,
                Intensity=0.35,
                ApplyComposition=False,
                LookAtOffsetY=1.6,
                TransitionDuration=0.3,
            )

        if _contains_any(text, ["横移", "平移", "侧移", "向右", "向左"]):
            direction_x = -1 if "向左" in text else 1
            return make_payload(
                MovementType="Track",
                SubjectName=_resolve_subject(text),
                Duration=2.5,
                Intensity=0.4,
                ApplyComposition=False,
                LookAtOffsetY=1.6,
                DirectionX=direction_x,
                DirectionY=0,
                TransitionDuration=0.3,
            )

        if _contains_any(text, ["跟拍", "跟随"]):
            return make_payload(
                MovementType="Follow",
                SubjectName=_resolve_subject(text),
                Duration=3.0,
                Intensity=0.5,
                FollowTightness=0.75,
                ApplyComposition=False,
                LookAtOffsetY=1.6,
            )

        return None


# ============================================================
# LLM Layer
# ============================================================

SEQUENCE_HINT_RE = re.compile(r"(连续镜头|三段运镜|三段|开场|导演调度|一组镜头|shot\s*list)", re.IGNORECASE)


def _build_system_prompt() -> str:
    return f"""
你是 Unity Cinemachine 虚拟摄影导演。
你的任务是把用户自然语言变成 Unity 可执行 JSON。

硬性限制：
1. 最终字段必须严格对齐 DEFAULT_PAYLOAD，只能使用这些字段名：
{json.dumps(DEFAULT_PAYLOAD, ensure_ascii=False, indent=2)}
2. MovementType 只能从这个列表中选择：{MOVEMENT_TYPES}
3. 不要输出 Markdown。
4. 不要输出解释。
5. 不要输出 WideShot / CloseUp / SuspensePreset 作为 MovementType。
6. WideShot / CloseUp / SuspensePreset 这类语义必须转换成 Push / Pull / Sink / Track / PanTilt / Follow / WhipPan。

镜头语义映射：
- 全景、全场、环境、交代空间、场馆：优先转换为 Pull。
- 推近、靠近、强调、压迫感、特写、近景：优先转换为 Push。
- 环视、扫视、摇向、看向：优先转换为 PanTilt。
- 横移、平移、侧移：优先转换为 Track。
- 跟拍、跟随：优先转换为 Follow。
- 升高、下降、俯视、俯瞰、低角度、仰拍：转换为 Sink，升高用正 Intensity，下降/低角度用负 Intensity。
- 快速切、甩、whip：转换为 WhipPan。

主体规则：
- 用户提到“主角A / A / 一号 / 主体A / 主角”，SubjectName 输出 "主角A"。
- 用户提到“主角B / B / 二号 / 主体B”，SubjectName 输出 "主角B"。
- 用户提到“全场 / 场馆 / 全景 / 环境”，SubjectName 可输出 "全场"。
- SubjectTag 默认输出 ""。

输出格式：
- 如果用户是连续镜头、三段运镜、开场、导演调度或一组镜头，输出 JSON array。
- 如果用户是单条动作，输出 JSON object。
- 只输出 JSON，不要输出任何 JSON 之外的文字。
""".strip()


def _extract_wrapped_sequence(parsed: Dict[str, Any]) -> Optional[List[Any]]:
    for key in ("shots", "payloads", "sequence", "instructions", "cameraPlan", "plan"):
        value = parsed.get(key)
        if isinstance(value, list):
            return value
    return None


class LLMPlanner:
    def plan(self, command: str) -> Union[Dict[str, Any], List[Dict[str, Any]]]:
        request_payload = {
            "model": OLLAMA_MODEL,
            "messages": [
                {"role": "system", "content": _build_system_prompt()},
                {"role": "user", "content": command},
            ],
            "stream": False,
            "format": "json",
        }

        response = requests.post(OLLAMA_URL, json=request_payload, timeout=60)
        response.raise_for_status()

        response_json = response.json()
        content = response_json["message"]["content"]
        parsed = extract_json(content)

        if isinstance(parsed, list):
            return self._normalize_payload_list(parsed)

        if isinstance(parsed, dict):
            wrapped_sequence = _extract_wrapped_sequence(parsed)
            if wrapped_sequence is not None:
                return self._normalize_payload_list(wrapped_sequence)

            normalized = normalize_payload(parsed)
            if SEQUENCE_HINT_RE.search(command):
                return [normalized]
            return normalized

        raise ValueError(f"Model output must be a JSON object or array, got: {type(parsed).__name__}")

    @staticmethod
    def _normalize_payload_list(items: List[Any]) -> List[Dict[str, Any]]:
        payloads = [normalize_payload(item) for item in items if isinstance(item, dict)]
        if not payloads:
            raise ValueError("Model output array did not contain any JSON objects")
        return payloads


# ============================================================
# Double-Decker Router
# ============================================================

class DoubleDeckerPlanner:
    def __init__(self) -> None:
        self.rule_planner = RuleBasedPlanner()
        self.llm_planner = LLMPlanner()

    def plan(
        self,
        command: str,
        mode: str = "auto",
    ) -> Tuple[str, Union[Dict[str, Any], List[Dict[str, Any]]]]:
        normalized_mode = mode.strip().lower()

        if normalized_mode == "rule":
            payload = self.rule_planner.try_plan(command)
            if payload is None:
                raise ValueError("规则层未能生成至少 2 条 payload，无法在 /mode rule 下继续。")
            return "rule", payload

        if normalized_mode == "llm":
            return "llm", self.llm_planner.plan(command)

        if normalized_mode == "auto":
            payload = self.rule_planner.try_plan(command)
            if payload is not None:
                return "rule", payload
            return "llm", self.llm_planner.plan(command)

        raise ValueError(f"未知 mode: {mode}. 支持 auto / rule / llm。")


# ============================================================
# CLI
# ============================================================

def _payload_count(payload: Union[Dict[str, Any], List[Dict[str, Any]]]) -> int:
    return len(payload) if isinstance(payload, list) else 1


def print_help() -> None:
    print(
        """
🎬 Double-Decker Camera Planner 已启动

命令：
- 输入自然语言：自动规划并发送
- /mode auto：自动路由
- /mode rule：只用规则层
- /mode llm：只用 LLM 层
- /preview xxx：只生成，不发送
- /exit：退出
""".strip()
    )


def generate(planner: DoubleDeckerPlanner, command: str, mode: str, should_send: bool) -> None:
    route, payload = planner.plan(command, mode=mode)
    sent = False
    send_error: Optional[str] = None

    if should_send:
        result = send_to_unity(payload)
        sent = result.ok
        send_error = result.error

    print(f"\nroute = {route}")
    print(f"payload count = {_payload_count(payload)}")
    print(json.dumps(payload, ensure_ascii=False, indent=2))
    print(f"sent to Unity = {str(sent).lower()}")
    if should_send and send_error:
        print(f"send error = {send_error}")
    if not should_send:
        print("preview only = true")


def main() -> None:
    planner = DoubleDeckerPlanner()
    mode = "auto"
    print_help()

    while True:
        try:
            user_input = input(f"\n[{mode}] 运镜指令: ").strip()
        except (EOFError, KeyboardInterrupt):
            print("\n已退出 Double-Decker Camera Planner")
            break

        if not user_input:
            continue

        lowered = user_input.lower()
        if lowered in {"/exit", "exit", "quit", "q"}:
            print("已退出 Double-Decker Camera Planner")
            break

        if lowered.startswith("/mode"):
            parts = user_input.split(maxsplit=1)
            if len(parts) != 2 or parts[1].strip().lower() not in {"auto", "rule", "llm"}:
                print("支持的模式：/mode auto, /mode rule, /mode llm")
                continue
            mode = parts[1].strip().lower()
            print(f"mode = {mode}")
            continue

        should_send = True
        command = user_input
        if lowered.startswith("/preview"):
            should_send = False
            command = user_input[len("/preview"):].strip()
            if not command:
                print("用法：/preview 先拍一个全景，然后推近主角")
                continue

        try:
            generate(planner, command, mode=mode, should_send=should_send)
        except requests.RequestException as exc:
            print(f"Ollama 请求失败: {exc}")
        except (KeyError, TypeError, ValueError, json.JSONDecodeError) as exc:
            print(f"规划失败: {exc}")
        except Exception as exc:
            print(f"未预期错误: {exc}")


if __name__ == "__main__":
    main()
