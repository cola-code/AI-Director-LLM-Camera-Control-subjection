import json
import socket
import time
from copy import deepcopy

# =========================
# Unity UDP 配置
# =========================
UNITY_IP = "127.0.0.1"
UNITY_PORT = 5000

# demo 模式：True = 每个测试发完后需要按回车继续；False = 自动等待后继续
DEMO_STEP_BY_STEP = True

# 每条指令执行完后额外等待几秒，留给 Unity 稳定
DEMO_EXTRA_WAIT_SECONDS = 1.0

# =========================
# 默认字段：对齐 Unity 的 LlmCameraInstructionPayload
# =========================
DEFAULT_PAYLOAD = {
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


# =========================
# Demo 测试序列！！！！！！！！！！！！！！！！！！
# =========================
DEMO_TESTS = [
    {
        "id": "2.2",
        "title": "测试 Push",
        "payload": {
            "MovementType": "Push",
            "SubjectName": "主角A",
            "Duration": 2.5,
            "Intensity": 0.5,
            "ApplyComposition": False,
            "LookAtOffsetY": 1.6,
        },
        "observe": [
            ("是否执行", "相机推近主体"),
            ("运动中是否抖", "不抖或轻微可接受"),
            ("结束后是否抖", "结束后稳定"),
            ("是否突然跳", "没有瞬移"),
            ("Console", "无红色报错"),
        ],
        "debug": [
            "确认 useForceCameraPosition = false",
            "确认 enableAngleConstraint = false",
            "确认 enableLineOfSight = false",
            "把 Intensity 降到 0.3 再测",
            "把 Duration 拉到 3.0 再测",
            "临时 enableSafeMove = false 再测",
            "如果 enableSafeMove = false 后不抖，问题在碰撞检测。",
            "如果还抖，问题在 RelativeClamp / FollowOffset / Cinemachine。",
        ],
    },
    {
        "id": "2.3",
        "title": "测试 Pull",
        "payload": {
            "MovementType": "Pull",
            "SubjectName": "主角A",
            "Duration": 2.5,
            "Intensity": 0.5,
            "ApplyComposition": False,
            "LookAtOffsetY": 1.6,
        },
        "observe": [
            ("是否执行", "相机拉远主体"),
            ("运动中是否抖", "不抖或轻微可接受"),
            ("结束后是否抖", "结束后稳定"),
            ("是否拉太远", "不超过合理距离"),
            ("Console", "无红色报错"),
        ],
        "debug": [
            "Intensity 降到 0.3",
            "Duration 改成 3.0",
            "maximumSubjectDistance 改成 8",
            "enableSafeMove = false 再测",
            "enableRelativeClamp = false 再测",
        ],
    },
    {
        "id": "3.1",
        "title": "测试升高 Sink 正数",
        "precondition": [
            "enableAngleConstraint = false",
            "enableLineOfSight = false",
        ],
        "payload": {
            "MovementType": "Sink",
            "SubjectName": "主角A",
            "Duration": 2.5,
            "Intensity": 0.35,
            "ApplyComposition": False,
            "LookAtOffsetY": 1.6,
        },
        "observe": [
            ("是否升高", "相机明显升高"),
            ("是否抖", "不抖或轻微可接受"),
            ("是否被拉回", "不应立刻回到原高度"),
        ],
        "debug": [
            "检查实际 JSON 里 MovementType 是否为 Sink",
            "检查 Intensity 是否为正数",
            "relativeMaxOffset.y 提高到 6.5",
            "maximumPitchAngle 暂时不用管，因为 AngleConstraint 是 false",
        ],
    },
    {
        "id": "3.2",
        "title": "测试下降 / 低角度 Sink 负数",
        "precondition": [
            "enableAngleConstraint = false",
            "enableLineOfSight = false",
        ],
        "payload": {
            "MovementType": "Sink",
            "SubjectName": "主角A",
            "Duration": 2.5,
            "Intensity": -0.25,
            "ApplyComposition": False,
            "LookAtOffsetY": 1.7,
        },
        "observe": [
            ("是否下降", "相机轻微下降"),
            ("是否贴地", "不应低于安全高度"),
            ("是否抖", "不应严重抖动"),
        ],
        "debug": [
            "Intensity 改成 -0.15",
            "Duration 改成 3.0",
            "relativeMinOffset.y 改成 1.3",
            "minimumGroundClearance 改成 1.0",
            "minimumSubjectDistance 改成 2.5",
            "enableSafeMove = false 再测",
            "记录：低角度在 enableSafeMove=false 后是否还抖？",
            "如果否，说明碰撞检测在和地面 / 主体 / Collider 打架。",
        ],
    },
]


CONTINUOUS_TEST_PAYLOADS = [
    {
        "MovementType": "Push",
        "SubjectName": "主角A",
        "Duration": 2.5,
        "Intensity": 0.35,
        "ApplyComposition": False,
        "LookAtOffsetY": 1.6,
    },
    {
        "MovementType": "Pull",
        "SubjectName": "主角A",
        "Duration": 2.5,
        "Intensity": 0.35,
        "ApplyComposition": False,
        "LookAtOffsetY": 1.6,
    },
    {
        "MovementType": "Sink",
        "SubjectName": "主角A",
        "Duration": 2.5,
        "Intensity": 0.25,
        "ApplyComposition": False,
        "LookAtOffsetY": 1.6,
    },
]


def normalize_payload(user_payload: dict) -> dict:
    """
    用默认值补齐缺失字段。
    """
    payload = deepcopy(DEFAULT_PAYLOAD)
    payload.update(user_payload)

    payload["MovementType"] = str(payload.get("MovementType", "Push"))
    payload["SubjectName"] = str(payload.get("SubjectName", ""))
    payload["SubjectTag"] = str(payload.get("SubjectTag", ""))

    payload["Priority"] = int(payload.get("Priority", 0))
    payload["Duration"] = max(0.01, float(payload.get("Duration", 1.0)))
    payload["Intensity"] = float(payload.get("Intensity", 1.0))

    payload["ApplyComposition"] = bool(payload.get("ApplyComposition", False))
    payload["CompositionX"] = min(1.0, max(0.0, float(payload.get("CompositionX", 0.5))))
    payload["CompositionY"] = min(1.0, max(0.0, float(payload.get("CompositionY", 0.5))))
    payload["CompositionBlendDuration"] = max(0.0, float(payload.get("CompositionBlendDuration", 0.35)))

    payload["DirectionX"] = float(payload.get("DirectionX", 1.0))
    payload["DirectionY"] = float(payload.get("DirectionY", 0.0))

    if abs(payload["DirectionX"]) < 1e-6 and abs(payload["DirectionY"]) < 1e-6:
        payload["DirectionX"] = 1.0
        payload["DirectionY"] = 0.0

    payload["UseLensPushPull"] = bool(payload.get("UseLensPushPull", False))
    payload["FollowTightness"] = min(1.0, max(0.0, float(payload.get("FollowTightness", 0.65))))
    payload["TransitionDuration"] = max(0.0, float(payload.get("TransitionDuration", 0.25)))

    payload["LookAtOffsetX"] = float(payload.get("LookAtOffsetX", 0.0))
    payload["LookAtOffsetY"] = float(payload.get("LookAtOffsetY", 1.5))
    payload["LookAtOffsetZ"] = float(payload.get("LookAtOffsetZ", 0.0))

    payload["KeepFollowAfterCompletion"] = bool(payload.get("KeepFollowAfterCompletion", True))

    return payload


def send_payload(user_payload: dict, label: str = "") -> dict:
    """
    发送一条 UDP 运镜指令到 Unity，并在端口侧输出当前测试信息。
    """
    payload = normalize_payload(user_payload)
    payload_text = json.dumps(payload, ensure_ascii=False)

    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp_socket:
        udp_socket.sendto(payload_text.encode("utf-8"), (UNITY_IP, UNITY_PORT))

    print("\n" + "=" * 70)
    if label:
        print(f"🧪 当前 UDP 测试：{label}")
    else:
        print("🧪 当前 UDP 测试：自定义指令")
    print(f"📡 已发送到 Unity: {UNITY_IP}:{UNITY_PORT}")
    print("📦 实际发送 Payload:")
    print(json.dumps(payload, ensure_ascii=False, indent=2))
    print("=" * 70)

    return payload


def print_observation_table(observe_items):
    print("\n观察项：")
    print("| 检查项 | 通过标准 | 结果 |")
    print("|---|---|---|")
    for item, standard in observe_items:
        print(f"| {item} | {standard} | ☐ 通过 / ☐ 不通过 |")


def print_debug_steps(debug_items):
    if not debug_items:
        return

    print("\n如果失败，按顺序排查：")
    for step in debug_items:
        print(f"☐ {step}")


def print_preconditions(preconditions):
    if not preconditions:
        return

    print("\n测试前 Inspector 建议保持：")
    for condition in preconditions:
        print(f"- {condition}")


def run_single_demo_test(test):
    test_id = test.get("id", "")
    title = test.get("title", "未命名测试")
    label = f"{test_id} {title}".strip()

    print("\n\n" + "#" * 70)
    print(f"# {label}")
    print("#" * 70)

    print_preconditions(test.get("precondition", []))

    print("\n将发送 JSON：")
    print(json.dumps(test["payload"], ensure_ascii=False, indent=2))

    print_observation_table(test.get("observe", []))
    print_debug_steps(test.get("debug", []))

    if DEMO_STEP_BY_STEP:
        input("\n确认 Unity 正在 Play，并准备观察后，按回车发送 UDP...")

    sent_payload = send_payload(test["payload"], label=label)

    wait_seconds = float(sent_payload.get("Duration", 1.0)) + DEMO_EXTRA_WAIT_SECONDS
    print(f"⏳ 等待 {wait_seconds:.1f} 秒，让当前动作执行完成...")
    time.sleep(wait_seconds)

    if DEMO_STEP_BY_STEP:
        input("本条测试观察完成后，按回车进入下一条...")


def run_continuous_demo_test():
    print("\n\n" + "#" * 70)
    print("# 4. 第四阶段：连续命令测试")
    print("#" * 70)

    print("\n测试前 Inspector 建议保持：")
    print("- enableAngleConstraint = false")
    print("- enableLineOfSight = false")
    print("- ApplyComposition = false")

    print("\n连续发送三条：")
    print("1. 拍主角A，慢慢推近，不要调整构图")
    print("2. 拍主角A，拉远一点，不要调整构图")
    print("3. 拍主角A，轻微升高，不要调整构图")

    print("\n观察项：")
    print("| 检查项 | 通过标准 | 结果 |")
    print("|---|---|---|")
    print("| UDP 是否收到三条 | Console 有三条日志 | ☐ 通过 / ☐ 不通过 |")
    print("| 是否执行三条 | 三条依次执行 | ☐ 通过 / ☐ 不通过 |")
    print("| 是否中途卡住 | 不应卡在 IsBusy | ☐ 通过 / ☐ 不通过 |")

    print("\n如果收到但不执行，检查：")
    print("☐ discardExpiredRealtimeInstructions = false")
    print("☐ realtimeInstructionTtlSeconds = 5")
    print("☐ keepOnlyLatestRealtimeInstruction = false")
    print("☐ Console 是否有“未找到主体”")
    print("☐ executor.IsBusy 是否一直 true")

    if DEMO_STEP_BY_STEP:
        input("\n确认 Unity 正在 Play，并准备观察后，按回车开始连续发送...")

    # 这里按“连续命令测试”的目的，故意快速连续发三条。
    # 如果 Unity 端 TTL 太短或 keepOnlyLatestRealtimeInstruction=true，可能会被丢弃，这是测试目的之一。
    for index, payload in enumerate(CONTINUOUS_TEST_PAYLOADS, start=1):
        label = f"4 连续命令测试 - 第 {index} 条 / 3"
        send_payload(payload, label=label)
        time.sleep(0.2)

    print("\n✅ 三条连续 UDP 已发送完毕。")
    print("现在看 Unity Console 是否收到三条，以及是否依次执行。")

    total_wait = sum(float(p.get("Duration", 1.0)) for p in CONTINUOUS_TEST_PAYLOADS) + 2.0
    print(f"⏳ 建议观察至少 {total_wait:.1f} 秒。")
    time.sleep(total_wait)

    if DEMO_STEP_BY_STEP:
        input("连续命令测试观察完成后，按回车返回菜单...")


def run_demo_mode():
    print("\n🚀 Demo 自动测试模式启动")
    print(f"目标 Unity UDP: {UNITY_IP}:{UNITY_PORT}")
    print(f"模式：{'每条按回车继续' if DEMO_STEP_BY_STEP else '自动连续执行'}")
    print("\n重要：如果你正在测试 Push / Pull / Sink 的基础稳定性，Unity Inspector 建议先保持：")
    print("- enableAngleConstraint = false")
    print("- enableLineOfSight = false")
    print("- ApplyComposition = false")
    print("- playMockSequenceOnStart = false")
    print("- 如果测试连续三条，建议 discardExpiredRealtimeInstructions=false 或 realtimeInstructionTtlSeconds=5")
    print("- 如果测试连续三条，建议 keepOnlyLatestRealtimeInstruction=false")

    if DEMO_STEP_BY_STEP:
        input("\n准备好后按回车开始第一条测试...")

    for test in DEMO_TESTS:
        run_single_demo_test(test)

    run_continuous_demo_test()

    print("\n🎉 Demo 测试序列全部结束。")


def send_builtin_test():
    test_payload = {
        "MovementType": "Push",
        "SubjectName": "主角A",
        "Duration": 2.5,
        "Intensity": 0.5,
        "ApplyComposition": False,
        "LookAtOffsetY": 1.6,
    }
    send_payload(test_payload, label="内置 Push 测试")


def interactive_mode():
    print("🎬 Unity UDP 测试端口工具已启动")
    print(f"目标地址: {UNITY_IP}:{UNITY_PORT}")
    print()
    print("用法：")
    print("1. 输入 test：发送默认 Push 测试指令")
    print("2. 输入 demo：按照测试清单逐项自动测试")
    print("3. 输入 single：粘贴单行 JSON")
    print("4. 输入 multi：粘贴多行 JSON，最后单独输入 END")
    print("5. 输入 exit：退出")
    print("-" * 50)

    while True:
        mode = input("\n请输入 test / demo / single / multi / exit:\n> ").strip().lower()

        if mode == "exit":
            print("👋 已退出")
            break

        if mode == "test":
            send_builtin_test()
            continue

        if mode == "demo":
            run_demo_mode()
            continue

        if mode == "single":
            raw = input("\n请粘贴单行 JSON:\n> ").strip()
            try:
                user_payload = json.loads(raw)
                if not isinstance(user_payload, dict):
                    print("❌ 目前只支持单个 JSON object。")
                    continue
                send_payload(user_payload, label="single 自定义 JSON")
            except json.JSONDecodeError as e:
                print("❌ JSON 格式错误：")
                print(e)
            continue

        if mode == "multi":
            print("\n请粘贴多行 JSON。粘贴完后，单独输入一行 END：")

            lines = []
            while True:
                line = input()
                if line.strip().upper() == "END":
                    break
                lines.append(line)

            raw = "\n".join(lines).strip()

            try:
                user_payload = json.loads(raw)
                if not isinstance(user_payload, dict):
                    print("❌ 目前只支持单个 JSON object。")
                    continue
                send_payload(user_payload, label="multi 自定义 JSON")
            except json.JSONDecodeError as e:
                print("❌ JSON 格式错误：")
                print(e)
            continue

        print("❌ 未识别命令，请输入 test / demo / single / multi / exit")


if __name__ == "__main__":
    interactive_mode()