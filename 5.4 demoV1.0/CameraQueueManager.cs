using System;
using System.Collections;
using System.Collections.Generic;
using DG.Tweening;
using Newtonsoft.Json;
using UnityEngine;

/// <summary>
/// 来自 LLM 的原始负载。
/// 保留 string MovementType，方便兼容“推 / push / dolly_in”这类自然语言输出。
/// </summary>
[Serializable]
public sealed class LlmCameraInstructionPayload
{
    public string MovementType = "Push";
    public string SubjectName = string.Empty;
    public string SubjectTag = string.Empty;
    public int Priority = 0;
    public float Duration = 1f;
    public float Intensity = 1f;

    public bool ApplyComposition = false;
    public float CompositionX = 0.5f;
    public float CompositionY = 0.5f;
    public float CompositionBlendDuration = 0.35f;

    public float DirectionX = 1f;
    public float DirectionY = 0f;
    public bool UseLensPushPull = false;
    public float FollowTightness = 0.65f;
    public float TransitionDuration = 0.25f;
    public float LookAtOffsetX = 0f;
    public float LookAtOffsetY = 1.5f;
    public float LookAtOffsetZ = 0f;
    public bool KeepFollowAfterCompletion = true;
}

/// <summary>
/// 场景主体的“先验知识”绑定。
/// 例如：
/// Alias = 主角A，Target = HeroA；
/// Alias = 全场，Target = 一个场馆中心 Anchor。
/// </summary>
[Serializable]
public sealed class SubjectAliasBinding
{
    public string Alias;
    public Transform Target;
    public string FallbackName;
    public string FallbackTag;
}

/// <summary>
/// 管理镜头指令优先级、主体解析和调度的“大脑中枢”。
/// </summary>
public sealed class CameraQueueManager : MonoBehaviour
{
    [Header("核心绑定")]
    [SerializeField] private CameraExecutor executor;

    [Header("主体先验知识")]
    [SerializeField] private List<SubjectAliasBinding> subjectBindings = new List<SubjectAliasBinding>();

    [Header("测试 / 调度")]
    [SerializeField] private bool playMockSequenceOnStart = true;
    [SerializeField] private float fallbackBridgeDuration = 0.2f;
    [SerializeField] private bool treatReceivedJsonAsRealtime = true;
    [SerializeField] private bool discardExpiredRealtimeInstructions = false;
    [SerializeField] private float realtimeInstructionTtlSeconds = 5f;
    [SerializeField] private bool keepOnlyLatestRealtimeInstruction = false;
    [SerializeField] private bool logQueueDiagnostics = true;
    [SerializeField] private float executionTimeoutPadding = 1.5f;

    private readonly List<QueuedInstruction> pendingInstructions = new List<QueuedInstruction>();
    private ulong insertionCounter;
    private Coroutine processCoroutine;
    private CameraInstruction lastCompletedInstruction;

    private sealed class QueuedInstruction
    {
        public CameraInstruction Instruction;
        public ulong Order;
        public float EnqueuedAt;
        public bool IsRealtime;
    }

    private void Reset()
    {
        executor = GetComponent<CameraExecutor>();
    }

    private void Awake()
    {
        if (executor == null)
        {
            executor = GetComponent<CameraExecutor>();
        }
    }

    private void Start()
    {
        if (playMockSequenceOnStart)
        {
            EnqueueMockSequence();
            EnsureProcessingLoop();
        }
    }

    /// <summary>
    /// 外部系统可直接推送强类型指令。
    /// </summary>
    public void EnqueueInstruction(CameraInstruction instruction)
    {
        EnqueueInstruction(instruction, false);
    }

    /// <summary>
    /// UDP / LLM 流式输入使用实时入队，启用 TTL 和可选的“只保留最新”策略。
    /// </summary>
    public void EnqueueRealtimeInstruction(CameraInstruction instruction)
    {
        EnqueueInstruction(instruction, true);
    }

    private void EnqueueInstruction(CameraInstruction instruction, bool isRealtime)
    {
        if (instruction == null)
        {
            return;
        }

        if (isRealtime && keepOnlyLatestRealtimeInstruction)
        {
            pendingInstructions.RemoveAll(item => item.IsRealtime);
        }

        CameraInstruction sanitized = SanitizeInstruction(instruction);
        QueuedInstruction queued = new QueuedInstruction
        {
            Instruction = sanitized,
            Order = insertionCounter++,
            EnqueuedAt = Time.time,
            IsRealtime = isRealtime
        };

        int insertIndex = pendingInstructions.Count;
        for (int i = 0; i < pendingInstructions.Count; i++)
        {
            CameraInstruction existing = pendingInstructions[i].Instruction;
            if (existing.Priority < queued.Instruction.Priority)
            {
                insertIndex = i;
                break;
            }
        }

        pendingInstructions.Insert(insertIndex, queued);
        LogQueue($"Enqueued {DescribeInstruction(queued.Instruction)} realtime={queued.IsRealtime} pending={pendingInstructions.Count}");
        EnsureProcessingLoop();
    }

    /// <summary>
    /// 外部系统可直接传入 JSON。
    /// 支持：
    /// 1. 单条对象
    /// 2. 数组
    /// 3. 中英混合的 MovementType 文本
    /// </summary>
    public void ReceiveShotList(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            string trimmed = json.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                List<LlmCameraInstructionPayload> payloads = JsonConvert.DeserializeObject<List<LlmCameraInstructionPayload>>(trimmed);
                if (payloads == null)
                {
                    return;
                }

                for (int i = 0; i < payloads.Count; i++)
                {
                    EnqueueInstruction(ConvertPayload(payloads[i]), treatReceivedJsonAsRealtime);
                }
            }
            else
            {
                LlmCameraInstructionPayload payload = JsonConvert.DeserializeObject<LlmCameraInstructionPayload>(trimmed);
                if (payload != null)
                {
                    EnqueueInstruction(ConvertPayload(payload), treatReceivedJsonAsRealtime);
                }
            }

            EnsureProcessingLoop();
        }
        catch (Exception ex)
        {
            Debug.LogError($"CameraQueueManager 解析 JSON 失败：{ex.Message}", this);
        }
    }

    private void EnsureProcessingLoop()
    {
        if (processCoroutine == null)
        {
            processCoroutine = StartCoroutine(ProcessQueue());
        }
    }

    private IEnumerator ProcessQueue()
    {
        while (pendingInstructions.Count > 0)
        {
            if (executor == null)
            {
                Debug.LogError("CameraQueueManager 缺少 CameraExecutor，无法继续调度。", this);
                processCoroutine = null;
                yield break;
            }

            if (executor.IsBusy)
            {
                yield return null;
                continue;
            }

            CameraInstruction nextInstruction = DequeueNextInstruction();
            if (nextInstruction == null)
            {
                yield return null;
                continue;
            }

            LogQueue($"Dequeued {DescribeInstruction(nextInstruction)} pending={pendingInstructions.Count}");
            Transform subject = ResolveSubject(nextInstruction);
            if (subject == null)
            {
                Debug.LogWarning($"未找到主体：{nextInstruction.SubjectName}，本条镜头被跳过。", this);
                continue;
            }

            if (lastCompletedInstruction != null)
            {
                TweenBridge bridge = new TweenBridge(executor.PlayBridgeTransition(lastCompletedInstruction, nextInstruction), nextInstruction.TransitionDuration, fallbackBridgeDuration);
                yield return WaitForTweenBridge(bridge);
            }

            LogQueue($"Executing {DescribeInstruction(nextInstruction)} subject={subject.name} subjectPosition={FormatVector(subject.position)}");
            executor.ExecuteInstruction(nextInstruction, subject);
            yield return WaitForExecutor(nextInstruction);
            lastCompletedInstruction = nextInstruction;
            LogQueue($"Completed {DescribeInstruction(nextInstruction)} pending={pendingInstructions.Count}");
        }

        processCoroutine = null;
    }

    private IEnumerator WaitForTweenBridge(TweenBridge bridge)
    {
        if (bridge.Tween == null)
        {
            float fallbackSeconds = Mathf.Max(bridge.TransitionSeconds, bridge.FallbackSeconds);
            if (fallbackSeconds > 0f)
            {
                yield return new WaitForSeconds(fallbackSeconds);
            }

            yield break;
        }

        while (bridge.Tween.active && bridge.Tween.IsPlaying())
        {
            yield return null;
        }
    }

    private IEnumerator WaitForExecutor(CameraInstruction instruction)
    {
        float startedAt = Time.time;
        float timeoutSeconds = GetInstructionTimeoutSeconds(instruction);

        while (executor != null && executor.IsBusy)
        {
            if (Time.time - startedAt > timeoutSeconds)
            {
                Debug.LogWarning(
                    $"CameraQueueManager execution timeout after {timeoutSeconds:F2}s: {DescribeInstruction(instruction)}. Releasing queue so later instructions can run.",
                    this);
                executor.ForceStopCurrentInstruction("CameraQueueManager execution timeout");
                yield break;
            }

            yield return null;
        }
    }

    private float GetInstructionTimeoutSeconds(CameraInstruction instruction)
    {
        if (instruction == null)
        {
            return Mathf.Max(0.5f, executionTimeoutPadding);
        }

        float expectedSeconds = instruction.Duration
            + instruction.TransitionDuration
            + (instruction.ApplyComposition ? instruction.CompositionBlendDuration : 0f);

        return Mathf.Max(0.5f, expectedSeconds + executionTimeoutPadding);
    }

    private CameraInstruction DequeueNextInstruction()
    {
        DropExpiredRealtimeInstructions();
        if (pendingInstructions.Count == 0)
        {
            return null;
        }

        CameraInstruction next = pendingInstructions[0].Instruction;
        pendingInstructions.RemoveAt(0);
        return next;
    }

    private void DropExpiredRealtimeInstructions()
    {
        if (!discardExpiredRealtimeInstructions || realtimeInstructionTtlSeconds <= 0f)
        {
            return;
        }

        float now = Time.time;
        int removed = pendingInstructions.RemoveAll(item =>
            item.IsRealtime && now - item.EnqueuedAt > realtimeInstructionTtlSeconds);

        if (removed > 0)
        {
            LogQueue($"Dropped expired realtime instructions count={removed} pending={pendingInstructions.Count}");
        }
    }

    private CameraInstruction ConvertPayload(LlmCameraInstructionPayload payload)
    {
        if (!TryParseMovementType(payload.MovementType, out MovementType movementType))
        {
            movementType = MovementType.Push;
        }

        return new CameraInstruction
        {
            MovementType = movementType,
            SubjectName = payload.SubjectName ?? string.Empty,
            SubjectTag = payload.SubjectTag ?? string.Empty,
            Priority = payload.Priority,
            Duration = payload.Duration,
            Intensity = payload.Intensity,
            ApplyComposition = payload.ApplyComposition,
            Composition = new Vector2(payload.CompositionX, payload.CompositionY),
            CompositionBlendDuration = payload.CompositionBlendDuration,
            Direction = new Vector2(payload.DirectionX, payload.DirectionY),
            UseLensPushPull = payload.UseLensPushPull,
            FollowTightness = payload.FollowTightness,
            TransitionDuration = payload.TransitionDuration,
            LookAtOffset = new Vector3(payload.LookAtOffsetX, payload.LookAtOffsetY, payload.LookAtOffsetZ),
            KeepFollowAfterCompletion = payload.KeepFollowAfterCompletion
        };
    }

    private CameraInstruction SanitizeInstruction(CameraInstruction instruction)
    {
        instruction.Duration = Mathf.Max(0.01f, instruction.Duration);
        instruction.CompositionBlendDuration = Mathf.Max(0f, instruction.CompositionBlendDuration);
        instruction.TransitionDuration = Mathf.Max(0f, instruction.TransitionDuration);
        instruction.Composition = new Vector2(Mathf.Clamp01(instruction.Composition.x), Mathf.Clamp01(instruction.Composition.y));
        instruction.FollowTightness = Mathf.Clamp01(instruction.FollowTightness);
        return instruction;
    }

    /// <summary>
    /// “先验知识对齐”：
    /// 1. 先查手动绑定的 alias
    /// 2. 再查 Name
    /// 3. 再查 Tag
    /// 4. 最后回退到当前镜头主体
    /// </summary>
    private Transform ResolveSubject(CameraInstruction instruction)
    {
        if (instruction == null)
        {
            return executor != null ? executor.CurrentSubject : null;
        }

        if (!string.IsNullOrWhiteSpace(instruction.SubjectName) && TryResolveByAlias(instruction.SubjectName, out Transform aliasTarget))
        {
            return aliasTarget;
        }

        if (!string.IsNullOrWhiteSpace(instruction.SubjectName))
        {
            GameObject exactObject = GameObject.Find(instruction.SubjectName);
            if (exactObject != null)
            {
                return exactObject.transform;
            }

            Transform fuzzyName = FindSceneTransformByNameContains(instruction.SubjectName);
            if (fuzzyName != null)
            {
                return fuzzyName;
            }
        }

        if (!string.IsNullOrWhiteSpace(instruction.SubjectTag))
        {
            Transform tagTarget = TryFindByTag(instruction.SubjectTag);
            if (tagTarget != null)
            {
                return tagTarget;
            }
        }

        if (executor != null && executor.CurrentSubject != null)
        {
            return executor.CurrentSubject;
        }

        return null;
    }

    private bool TryResolveByAlias(string alias, out Transform target)
    {
        //debug log
        Debug.Log($"输入 alias: [{alias}]");
        
        target = null;
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        for (int i = 0; i < subjectBindings.Count; i++)
        {
            SubjectAliasBinding binding = subjectBindings[i];
            if (binding == null || string.IsNullOrWhiteSpace(binding.Alias))
            {
                continue;
            }
            //debug log！
            Debug.Log($"绑定 alias: [{binding.Alias}]");

            if (!string.Equals(binding.Alias.Trim(), alias.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (binding.Target != null)
            {
                target = binding.Target;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(binding.FallbackName))
            {
                GameObject byName = GameObject.Find(binding.FallbackName);
                if (byName != null)
                {
                    target = byName.transform;
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(binding.FallbackTag))
            {
                target = TryFindByTag(binding.FallbackTag);
                if (target != null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private Transform FindSceneTransformByNameContains(string keyword)
    {
        Transform[] allTransforms = FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        for (int i = 0; i < allTransforms.Length; i++)
        {
            Transform candidate = allTransforms[i];
            if (candidate == null)
            {
                continue;
            }

            if (candidate.name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return candidate;
            }
        }

        return null;
    }

    private Transform TryFindByTag(string tag)
    {
        try
        {
            GameObject tagged = GameObject.FindGameObjectWithTag(tag);
            return tagged != null ? tagged.transform : null;
        }
        catch (UnityException)
        {
            return null;
        }
    }

    private bool TryParseMovementType(string rawValue, out MovementType movementType)
    {
        string token = NormalizeToken(rawValue);
        switch (token)
        {
            case "推":
            case "push":
            case "dollyin":
            case "dolly":
                movementType = MovementType.Push;
                return true;

            case "拉":
            case "pull":
            case "dollyout":
                movementType = MovementType.Pull;
                return true;

            case "摇":
            case "pan":
            case "tilt":
            case "pantilt":
                movementType = MovementType.PanTilt;
                return true;

            case "移":
            case "track":
            case "truck":
            case "move":
                movementType = MovementType.Track;
                return true;

            case "跟":
            case "follow":
            case "followshot":
                movementType = MovementType.Follow;
                return true;

            case "降":
            case "升":
            case "升降":
            case "sink":
            case "crane":
            case "pedestal":
            case "rise":
                movementType = MovementType.Sink;
                return true;

            case "甩":
            case "whip":
            case "whippan":
                movementType = MovementType.WhipPan;
                return true;

            default:
                movementType = MovementType.Push;
                return false;
        }
    }

    private string NormalizeToken(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return string.Empty;
        }

        string token = rawValue.Trim().ToLowerInvariant();
        token = token.Replace("_", string.Empty);
        token = token.Replace("-", string.Empty);
        token = token.Replace(" ", string.Empty);
        return token;
    }

    private void LogQueue(string message)
    {
        if (!logQueueDiagnostics)
        {
            return;
        }

        Debug.Log($"[CameraQueue] {message}", this);
    }

    private string DescribeInstruction(CameraInstruction instruction)
    {
        if (instruction == null)
        {
            return "<null>";
        }

        string subject = string.IsNullOrWhiteSpace(instruction.SubjectName)
            ? instruction.SubjectTag
            : instruction.SubjectName;

        return $"{instruction.MovementType} subject='{subject}' duration={instruction.Duration:F2} priority={instruction.Priority}";
    }

    private string FormatVector(Vector3 value)
    {
        return $"({value.x:F2}, {value.y:F2}, {value.z:F2})";
    }

    /// <summary>
    /// Start 中的 4 段测试序列：
    /// 1. 推镜头看主角A（2秒）
    /// 2. 甩镜头切向主角B（0.5秒）
    /// 3. 构图切至左三分之一并跟拍B移动（3秒）
    /// 4. 缓慢升降俯瞰全场（4秒）
    /// </summary>
    private void EnqueueMockSequence()
    {
        EnqueueInstruction(new CameraInstruction
        {
            MovementType = MovementType.Push,
            SubjectName = "主角A",
            Priority = 10,
            Duration = 2f,
            Intensity = 1.15f,
            ApplyComposition = true,
            Composition = new Vector2(0.5f, 0.52f),
            CompositionBlendDuration = 0.35f,
            LookAtOffset = new Vector3(0f, 1.5f, 0f),
            TransitionDuration = 0.2f
        });

        EnqueueInstruction(new CameraInstruction
        {
            MovementType = MovementType.WhipPan,
            SubjectName = "主角B",
            Priority = 10,
            Duration = 0.5f,
            Intensity = 1f,
            Direction = Vector2.right,
            LookAtOffset = new Vector3(0f, 1.5f, 0f),
            TransitionDuration = 0.1f
        });

        EnqueueInstruction(new CameraInstruction
        {
            MovementType = MovementType.Follow,
            SubjectName = "主角B",
            Priority = 10,
            Duration = 3f,
            Intensity = 0.9f,
            ApplyComposition = true,
            Composition = new Vector2(0.33f, 0.5f),
            CompositionBlendDuration = 0.4f,
            FollowTightness = 0.85f,
            KeepFollowAfterCompletion = true,
            LookAtOffset = new Vector3(0f, 1.5f, 0f),
            TransitionDuration = 0.25f
        });

        EnqueueInstruction(new CameraInstruction
        {
            MovementType = MovementType.Sink,
            SubjectName = "全场",
            Priority = 10,
            Duration = 4f,
            Intensity = 2.25f,
            ApplyComposition = true,
            Composition = new Vector2(0.5f, 0.62f),
            CompositionBlendDuration = 0.6f,
            LookAtOffset = new Vector3(0f, 0.5f, 0f),
            TransitionDuration = 0.35f
        });
    }

    private readonly struct TweenBridge
    {
        public TweenBridge(Tween tween, float transitionSeconds, float fallbackSeconds)
        {
            Tween = tween;
            TransitionSeconds = transitionSeconds;
            FallbackSeconds = fallbackSeconds;
        }

        public Tween Tween { get; }
        public float TransitionSeconds { get; }
        public float FallbackSeconds { get; }
    }
}
