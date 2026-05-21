using System;
using DG.Tweening;
using Unity.Cinemachine;
using Unity.Cinemachine.TargetTracking;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// 七字诀运镜枚举。
/// 这里使用英文枚举名，方便与 JSON / LLM 输出对齐；中文含义写在注释中。
/// </summary>
public enum MovementType
{
    /// <summary>推：镜头沿镜头轴心向主体逼近。</summary>
    Push,

    /// <summary>拉：镜头沿镜头轴心离开主体。</summary>
    Pull,

    /// <summary>摇：机位锁定，仅做水平/俯仰扫视。</summary>
    PanTilt,

    /// <summary>移：机位横向或纵向平行平移。</summary>
    Track,

    /// <summary>跟：与目标保持相对距离并通过阻尼调节跟拍紧度。</summary>
    Follow,

    /// <summary>降：升降镜头。正值表示上升，负值表示下降。</summary>
    Sink,

    /// <summary>甩：极速甩镜头，通常用于转场或强调冲击感。</summary>
    WhipPan
}

/// <summary>
/// QueueManager 与 Executor 共享的镜头指令结构。
/// 除了题目要求的核心字段外，额外预留了构图、方向、跟拍紧度等扩展位。
/// </summary>
[Serializable]
public class CameraInstruction
{
    [Header("核心字段")]
    public MovementType MovementType = MovementType.Push;
    public string SubjectName = string.Empty;
    public string SubjectTag = string.Empty;
    public int Priority = 0;
    public float Duration = 1f;
    public float Intensity = 1f;

    [Header("构图")]
    public bool ApplyComposition = false;
    [Tooltip("0~1 屏幕归一化坐标；例如 (0.33, 0.5) 表示左三分之一。")]
    public Vector2 Composition = new Vector2(0.5f, 0.5f);
    public float CompositionBlendDuration = 0.35f;

    [Header("动作扩展")]
    [Tooltip("移镜头时解释为右/上方向权重，摇镜头时解释为水平/俯仰权重。")]
    public Vector2 Direction = Vector2.right;
    public bool UseLensPushPull = false;
    [Range(0f, 1f)]
    public float FollowTightness = 0.65f;
    public float TransitionDuration = 0.25f;
    public Vector3 LookAtOffset = new Vector3(0f, 1.5f, 0f);
    public bool KeepFollowAfterCompletion = true;
}

/// <summary>
/// 负责真正执行运镜的“执行小脑”。
/// 设计目标：
/// 1. 所有位移动作先做世界空间预测，再统一走 ClampPosition 防火墙。
/// 2. 所有非线性平滑运动都交给 DOTween。
/// 3. 兼容 Cinemachine 3 + URP Motion Blur。
/// </summary>
public sealed class CameraExecutor : MonoBehaviour
{
    [Header("核心绑定")]
    [SerializeField] private CinemachineCamera virtualCamera;
    [SerializeField] private Volume motionBlurVolume;

    [Header("场馆边界 / 物理限位")]
    [SerializeField] private Vector3 arenaMinBounds = new Vector3(-25f, 0.8f, -25f);
    [SerializeField] private Vector3 arenaMaxBounds = new Vector3(25f, 18f, 25f);
    [SerializeField] private LayerMask collisionMask = ~0;
    [SerializeField] private float collisionRadius = 0.45f;
    [SerializeField] private float collisionPadding = 0.45f;
    [SerializeField] private float groundProbeHeight = 32f;
    [SerializeField] private float minimumGroundClearance = 0.8f;
    [SerializeField] private float minimumSubjectDistance = 2f;
    [SerializeField] private float maximumSubjectDistance = 10f;
    [SerializeField] private Vector3 relativeMinOffset = new Vector3(-6f, 1.6f, -10f);
    [SerializeField] private Vector3 relativeMaxOffset = new Vector3(6f, 5.5f, 10f);
    [SerializeField] private float minimumPitchAngle = 8f;
    [SerializeField] private float maximumPitchAngle = 35f;
    [SerializeField] private float angleCorrectionSpeed = 10f;
    [SerializeField] private Vector2 controllerSpeedLooseTight = new Vector2(6f, 18f);

    [Header("Debug / Isolation Switches")]
    [SerializeField] private bool useForceCameraPosition = false;
    [SerializeField] private bool enableSafeMove = true;
    [SerializeField] private bool enableLineOfSight = false;
    [SerializeField] private bool enableAngleConstraint = false;
    [SerializeField] private bool enableRelativeClamp = true;
    [SerializeField] private bool logExecutorDiagnostics = true;
    [SerializeField] private bool snapToValidRangeBeforeFirstInstruction = true;
    [SerializeField] private bool forceCameraDuringScriptedMove = true;

    [Header("动作标尺")]
    [SerializeField] private float pushPullDistancePerIntensity = 2.25f;
    [SerializeField] private float zoomFovPerIntensity = 10f;
    [SerializeField] private float trackDistancePerIntensity = 2f;
    [SerializeField] private float sinkDistancePerIntensity = 1.5f;
    [SerializeField] private float panScreenUnitsPerIntensity = 0.18f;
    [SerializeField] private float whipExtraDegreesPerIntensity = 35f;
    [SerializeField] private Vector2 fieldOfViewRange = new Vector2(18f, 75f);
    [SerializeField] private Vector3 defaultLookAtOffset = new Vector3(0f, 1.6f, 0f);
    [SerializeField] private Vector3 defaultCameraLocalOffset = new Vector3(0f, 2f, -6f);

    [Header("甩镜头 Motion Blur")]
    [SerializeField] private float whipBlurIntensity = 0.85f;
    [SerializeField] private MotionBlurMode whipBlurMode = MotionBlurMode.CameraOnly;
    [SerializeField] private MotionBlurQuality whipBlurQuality = MotionBlurQuality.Medium;

    public bool IsBusy { get; private set; }
    public Transform CurrentSubject => boundSubject;

    /// <summary>
    /// 当甩镜头开始/结束时触发，可供外部系统挂接自定义的 Motion Blur 或 UI 闪切效果。
    /// </summary>
    public event Action<bool> MotionBlurStateChanged;

    private CinemachineFollow followComponent;
    private CinemachineRotationComposer rotationComposer;
    private MotionBlur motionBlurComponent;

    private Transform trackingProxy;
    private Transform lookAtProxy;
    private Transform boundSubject;
    private Transform previousSubject;

    private CameraInstruction activeInstruction;

    private Tween activeTween;
    private Tween compositionTween;
    private Tween subjectBlendTween;
    private Tween motionBlurTween;

    private Vector2 compositionTweenValue;
    private float followTightnessTweenValue;
    private float motionBlurTweenValue;
    private float targetBlend = 1f;
    private float externalFollowTightness = 0.65f;

    private Vector3 subjectBlendLookOffsetFrom;
    private Vector3 currentLookAtOffset;
    private float cachedMotionBlurIntensity;
    private Vector3 desiredCameraWorldPosition;
    private Vector3 cameraMoveStartWorldPosition;
    private Vector3 cameraMoveTargetWorldPosition;
    private Vector3 instructionStartCameraPosition;
    private Vector3 instructionRawTargetWorldPosition;
    private Vector3 instructionSanitizedTargetWorldPosition;
    private SanitizeDiagnostics instructionSanitizeDiagnostics;
    private float cameraMoveProgress;
    private bool hasDesiredCameraWorldPosition;
    private bool cameraMoveControllerActive;
    private bool hasInstructionMoveTarget;
    private bool hasExecutedAnyInstruction;
    private readonly RaycastHit[] physicsHitBuffer = new RaycastHit[16];

    private struct SanitizeDiagnostics
    {
        public Vector3 CurrentCamera;
        public Vector3 RawTarget;
        public Vector3 AfterRelativeClamp;
        public Vector3 AfterAngleConstraint;
        public Vector3 AfterSafeMove;
        public Vector3 AfterLineOfSight;
        public Vector3 FinalSanitized;
        public string DominantCorrectionLayer;
        public float DominantCorrectionDistance;
        public bool RelativeClampChanged;
        public bool AngleConstraintChanged;
        public bool SafeMoveChanged;
        public bool LineOfSightChanged;
        public bool FinalClampChanged;
    }

    private void Reset()
    {
        virtualCamera = GetComponent<CinemachineCamera>();
    }

    private void Awake()
    {
        EnsureCameraPipeline();
        CacheMotionBlurComponent();
    }

    private void LateUpdate()
    {
        UpdateSubjectProxies();
        UpdateCameraController();
    }

    private void OnDestroy()
    {
        activeTween?.Kill();
        compositionTween?.Kill();
        subjectBlendTween?.Kill();
        motionBlurTween?.Kill();
    }

    /// <summary>
    /// 动态设置 LookAt / Follow 目标。
    /// 这里通过代理点承接真实主体，切换主体时可以先平滑移动代理点，再交给 Cinemachine 跟踪。
    /// </summary>
    public void SetLookTarget(Transform subject)
    {
        BindSubject(subject, defaultLookAtOffset, 0.2f, false);
    }

    /// <summary>
    /// 构图接口使用 0~1 的屏幕归一化坐标。
    /// 例如 (0.5, 0.5) 为正中，(0.33, 0.5) 约等于左三分之一。
    /// </summary>
    public Tween SetComposition(float screenX, float screenY, float duration)
    {
        EnsureCameraPipeline();

        Vector2 normalizedTarget = new Vector2(Mathf.Clamp01(screenX), Mathf.Clamp01(screenY));
        Vector2 centeredTarget = normalizedTarget - new Vector2(0.5f, 0.5f);

        if (duration <= 0f)
        {
            ApplyComposition(centeredTarget);
            return null;
        }

        compositionTween?.Kill();
        compositionTweenValue = rotationComposer.Composition.ScreenPosition;
        compositionTween = DOTween
            .To(() => compositionTweenValue, value =>
            {
                compositionTweenValue = value;
                ApplyComposition(value);
            }, centeredTarget, duration)
            .SetEase(Ease.InOutSine)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this);

        return compositionTween;
    }

    /// <summary>
    /// 对外暴露的基础动作接口。
    /// QueueManager 会先设置 activeInstruction，再调用此入口。
    /// </summary>
    public Tween ExecuteAction(MovementType type, float intensity, float duration)
    {
        EnsureCameraPipeline();

        switch (type)
        {
            case MovementType.Push:
                return CreatePushPullTween(Mathf.Abs(intensity), duration);
            case MovementType.Pull:
                return CreatePushPullTween(-Mathf.Abs(intensity), duration);
            case MovementType.PanTilt:
                return CreatePanTiltTween(intensity, duration);
            case MovementType.Track:
                return CreateTrackTween(intensity, duration);
            case MovementType.Follow:
                return CreateFollowTween(intensity, duration);
            case MovementType.Sink:
                return CreateSinkTween(intensity, duration);
            case MovementType.WhipPan:
                return CreateWhipPanTween(intensity, duration);
            default:
                return null;
        }
    }

    /// <summary>
    /// QueueManager 的主入口：
    /// 1. 切换目标
    /// 2. 可选平滑构图
    /// 3. 执行对应运镜
    /// </summary>
    public Tween ExecuteInstruction(CameraInstruction instruction, Transform subject)
    {
        EnsureCameraPipeline();
        KillRuntimeTweens();

        activeInstruction = instruction ?? new CameraInstruction();
        currentLookAtOffset = activeInstruction.LookAtOffset;
        hasInstructionMoveTarget = false;

        bool hardCutSubject = activeInstruction.MovementType == MovementType.WhipPan;
        if (subject != null)
        {
            BindSubject(subject, currentLookAtOffset, activeInstruction.TransitionDuration, hardCutSubject);
        }

        SnapToValidRangeBeforeFirstInstructionIfNeeded(subject);
        instructionStartCameraPosition = GetCurrentCameraWorldPosition();
        hasExecutedAnyInstruction = true;

        LogExecutor(
            $"Start {activeInstruction.MovementType} subject={(subject != null ? subject.name : "<null>")} " +
            $"camera={FormatVector(instructionStartCameraPosition)} lookAt={FormatVector(GetCurrentLookAtWorldPosition())} " +
            $"vcam={(virtualCamera != null ? virtualCamera.name : "<null>")} vcamEnabled={(virtualCamera != null && virtualCamera.isActiveAndEnabled)} " +
            $"follow={(followComponent != null)} followOffset={(followComponent != null ? FormatVector(followComponent.FollowOffset) : "<null>")} " +
            $"safeMove={enableSafeMove} relativeClamp={enableRelativeClamp} angleConstraint={enableAngleConstraint} lineOfSight={enableLineOfSight}");

        Sequence sequence = DOTween.Sequence().SetUpdate(UpdateType.Late).SetTarget(this);

        Tween actionTween = ExecuteAction(activeInstruction.MovementType, activeInstruction.Intensity, activeInstruction.Duration);
        if (actionTween != null)
        {
            sequence.Append(actionTween);
        }
        else
        {
            sequence.AppendInterval(Mathf.Max(0.01f, activeInstruction.Duration));
        }

        if (activeInstruction.ApplyComposition)
        {
            Tween compTween = SetComposition(
                activeInstruction.Composition.x,
                activeInstruction.Composition.y,
                activeInstruction.CompositionBlendDuration);

            if (compTween != null)
            {
                sequence.Join(compTween);
            }
        }

        MarkBusy(sequence);
        return sequence;
    }

    public void ForceStopCurrentInstruction(string reason)
    {
        if (!string.IsNullOrWhiteSpace(reason))
        {
            Debug.LogWarning($"CameraExecutor force stopped current instruction: {reason}", this);
        }

        KillRuntimeTweens();
        cameraMoveControllerActive = false;
    }

    /// <summary>
    /// 镜头桥接过渡。
    /// 用于在相邻两条指令之间插入一段“缓冲帧”，避免推完立刻生硬地摇或切目标。
    /// </summary>
    public Tween PlayBridgeTransition(CameraInstruction previous, CameraInstruction next)
    {
        EnsureCameraPipeline();

        float duration = Mathf.Max(0.05f, next != null ? next.TransitionDuration : 0.2f);
        Vector2 currentComposition = GetCurrentComposition01();
        Vector2 bridgeComposition = next != null && next.ApplyComposition
            ? Vector2.Lerp(currentComposition, next.Composition, 0.5f)
            : Vector2.Lerp(currentComposition, new Vector2(0.5f, 0.5f), 0.35f);

        float bridgeTightness = next != null ? Mathf.Lerp(0.45f, next.FollowTightness, 0.5f) : 0.5f;

        Sequence bridge = DOTween.Sequence().SetUpdate(UpdateType.Late).SetTarget(this);
        Tween compTween = SetComposition(bridgeComposition.x, bridgeComposition.y, duration);
        Tween dampingTween = TweenFollowDamping(bridgeTightness, duration);

        if (compTween != null)
        {
            bridge.Join(compTween);
        }

        if (dampingTween != null)
        {
            bridge.Join(dampingTween);
        }

        return bridge;
    }

    /// <summary>
    /// 兼容旧调用。真实限位已经改为相对主体空间。
    /// </summary>
    public Vector3 ClampPosition(Vector3 targetPos)
    {
        return ReplaceClampPosition(targetPos);
    }

    /// <summary>
    /// 相对主体的局部空间限位：先限制 camera-target offset，再映射回世界坐标。
    /// </summary>
    public Vector3 ReplaceClampPosition(Vector3 targetPos)
    {
        Vector3 targetPoint = GetCurrentLookAtWorldPosition();
        Quaternion referenceRotation = boundSubject != null ? boundSubject.rotation : Quaternion.identity;
        Vector3 localOffset = Quaternion.Inverse(referenceRotation) * (targetPos - targetPoint);

        localOffset.x = Mathf.Clamp(localOffset.x, Mathf.Min(relativeMinOffset.x, relativeMaxOffset.x), Mathf.Max(relativeMinOffset.x, relativeMaxOffset.x));
        localOffset.y = Mathf.Clamp(localOffset.y, Mathf.Min(relativeMinOffset.y, relativeMaxOffset.y), Mathf.Max(relativeMinOffset.y, relativeMaxOffset.y));
        localOffset.z = Mathf.Clamp(localOffset.z, Mathf.Min(relativeMinOffset.z, relativeMaxOffset.z), Mathf.Max(relativeMinOffset.z, relativeMaxOffset.z));

        Vector3 worldOffset = referenceRotation * localOffset;
        if (worldOffset.sqrMagnitude < 0.0001f)
        {
            worldOffset = referenceRotation * defaultCameraLocalOffset;
        }

        float distance = worldOffset.magnitude;
        float minDistance = Mathf.Max(0.01f, minimumSubjectDistance);
        float maxDistance = Mathf.Max(minDistance, maximumSubjectDistance);
        worldOffset = worldOffset.normalized * Mathf.Clamp(distance, minDistance, maxDistance);

        return ClampWorldAndGround(targetPoint + worldOffset);
    }

    /// <summary>
    /// 约束 camera->target 的俯仰角，避免低贴地或头顶俯拍一类异常镜头。
    /// </summary>
    public Vector3 ApplyAngleConstraint(Vector3 cameraPos, Vector3 targetPos)
    {
        return ApplyAngleConstraint(cameraPos, targetPos, Time.deltaTime);
    }

    /// <summary>
    /// 保证主体和相机之间无遮挡。检测从目标到相机，便于把相机拉到遮挡物前方。
    /// </summary>
    public Vector3 EnsureLineOfSight(Vector3 cameraPos, Vector3 targetPos)
    {
        Vector3 targetToCamera = cameraPos - targetPos;
        float distance = targetToCamera.magnitude;
        if (distance <= 0.001f)
        {
            return cameraPos;
        }

        Vector3 direction = targetToCamera / distance;
        if (!TryRaycast(targetPos, direction, distance, out RaycastHit hit))
        {
            return cameraPos;
        }

        Vector3 corrected = hit.point - direction * (collisionRadius + collisionPadding);
        return ClampWorldAndGround(corrected);
    }

    private void EnsureCameraPipeline()
    {
        if (virtualCamera == null)
        {
            virtualCamera = GetComponent<CinemachineCamera>();
        }

        if (virtualCamera == null)
        {
            Debug.LogError("CameraExecutor 需要绑定 CinemachineCamera。", this);
            enabled = false;
            return;
        }

        followComponent = virtualCamera.GetComponent<CinemachineFollow>();
        if (followComponent == null)
        {
            followComponent = virtualCamera.gameObject.AddComponent<CinemachineFollow>();
        }

        rotationComposer = virtualCamera.GetComponent<CinemachineRotationComposer>();
        if (rotationComposer == null)
        {
            rotationComposer = virtualCamera.gameObject.AddComponent<CinemachineRotationComposer>();
        }

        TrackerSettings settings = followComponent.TrackerSettings;
        settings.BindingMode = BindingMode.WorldSpace;
        settings.AngularDampingMode = AngularDampingMode.Euler;
        // Position is owned by this executor through FollowOffset. Cinemachine keeps aim/composition only.
        settings.PositionDamping = Vector3.zero;
        settings.RotationDamping = Vector3.zero;
        settings.QuaternionDamping = 0f;
        followComponent.TrackerSettings = settings;

        if (trackingProxy == null)
        {
            trackingProxy = CreateProxy("[CameraExecutor] TrackingProxy");
        }

        if (lookAtProxy == null)
        {
            lookAtProxy = CreateProxy("[CameraExecutor] LookAtProxy");
        }

        virtualCamera.Target.TrackingTarget = trackingProxy;
        virtualCamera.Target.LookAtTarget = lookAtProxy;
        virtualCamera.Target.CustomLookAtTarget = true;

        if (rotationComposer.Composition.HardLimits.Enabled == false)
        {
            ScreenComposerSettings composition = rotationComposer.Composition;
            composition.HardLimits.Enabled = true;
            composition.HardLimits.Size = new Vector2(0.9f, 0.9f);
            composition.Validate();
            rotationComposer.Composition = composition;
        }

        if (currentLookAtOffset == Vector3.zero)
        {
            currentLookAtOffset = defaultLookAtOffset;
        }
    }

    private void CacheMotionBlurComponent()
    {
        if (motionBlurVolume == null || motionBlurVolume.profile == null)
        {
            return;
        }

        if (motionBlurVolume.profile.TryGet(out motionBlurComponent))
        {
            cachedMotionBlurIntensity = motionBlurComponent.intensity.value;
            motionBlurComponent.mode.overrideState = true;
            motionBlurComponent.quality.overrideState = true;
            motionBlurComponent.intensity.overrideState = true;
            motionBlurComponent.clamp.overrideState = true;
            motionBlurComponent.mode.value = whipBlurMode;
            motionBlurComponent.quality.value = whipBlurQuality;
        }
    }

    private Transform CreateProxy(string proxyName)
    {
        GameObject proxy = new GameObject(proxyName);
        proxy.transform.SetParent(transform, true);
        proxy.transform.position = GetCurrentCameraWorldPosition() + transform.forward * 3f;
        proxy.transform.rotation = Quaternion.identity;
        return proxy.transform;
    }

    private void BindSubject(Transform subject, Vector3 lookOffset, float blendDuration, bool hardCut)
    {
        if (subject == null)
        {
            return;
        }

        EnsureCameraPipeline();

        Vector3 preservedCameraPosition = GetCurrentCameraWorldPosition();

        if (boundSubject == null || hardCut || blendDuration <= 0f)
        {
            boundSubject = subject;
            previousSubject = subject;
            currentLookAtOffset = lookOffset;
            subjectBlendLookOffsetFrom = lookOffset;
            targetBlend = 1f;
            UpdateSubjectProxies();
            SnapFollowOffsetToWorldPosition(preservedCameraPosition);
            return;
        }

        previousSubject = boundSubject;
        subjectBlendLookOffsetFrom = currentLookAtOffset;
        boundSubject = subject;
        currentLookAtOffset = lookOffset;
        targetBlend = 0f;

        subjectBlendTween?.Kill();
        subjectBlendTween = DOTween
            .To(() => targetBlend, value =>
            {
                targetBlend = value;
                UpdateSubjectProxies();
            }, 1f, blendDuration)
            .SetEase(Ease.InOutSine)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this)
            .OnComplete(() =>
            {
                previousSubject = boundSubject;
                targetBlend = 1f;
                UpdateSubjectProxies();
            });

        UpdateSubjectProxies();
        SnapFollowOffsetToWorldPosition(preservedCameraPosition);
    }

    private void UpdateSubjectProxies()
    {
        if (trackingProxy == null || lookAtProxy == null)
        {
            return;
        }

        if (boundSubject == null)
        {
            return;
        }

        if (previousSubject == null)
        {
            previousSubject = boundSubject;
        }

        Vector3 trackingFrom = previousSubject.position;
        Vector3 trackingTo = boundSubject.position;
        Vector3 lookFrom = previousSubject.position + subjectBlendLookOffsetFrom;
        Vector3 lookTo = boundSubject.position + currentLookAtOffset;

        float blend = Mathf.Clamp01(targetBlend);
        trackingProxy.position = Vector3.Lerp(trackingFrom, trackingTo, blend);
        lookAtProxy.position = Vector3.Lerp(lookFrom, lookTo, blend);
    }

    private void UpdateCameraController()
    {
        if (followComponent == null || trackingProxy == null)
        {
            return;
        }

        Vector3 currentPosition = GetCurrentCameraWorldPosition();
        if (!hasDesiredCameraWorldPosition)
        {
            desiredCameraWorldPosition = currentPosition;
            hasDesiredCameraWorldPosition = true;
        }

        float deltaTime = Mathf.Max(Time.deltaTime, 0.0001f);
        float maxStep = Mathf.Lerp(controllerSpeedLooseTight.x, controllerSpeedLooseTight.y, externalFollowTightness) * deltaTime;
        bool reachedDesired = false;
        Vector3 predictedPosition;
        if (cameraMoveControllerActive)
        {
            predictedPosition = Vector3.MoveTowards(currentPosition, desiredCameraWorldPosition, maxStep);
            reachedDesired = Vector3.SqrMagnitude(predictedPosition - desiredCameraWorldPosition) < 0.0004f;
        }
        else
        {
            predictedPosition = trackingProxy.position + followComponent.FollowOffset;
        }

        Vector3 lookAtPosition = GetCurrentLookAtWorldPosition();
        if (enableRelativeClamp)
        {
            predictedPosition = ReplaceClampPosition(predictedPosition);
        }

        if (enableAngleConstraint)
        {
            predictedPosition = ApplyAngleConstraint(predictedPosition, lookAtPosition, deltaTime);
        }

        if (enableSafeMove)
        {
            predictedPosition = SafeMove(currentPosition, predictedPosition);
        }

        if (enableLineOfSight)
        {
            predictedPosition = EnsureLineOfSight(predictedPosition, lookAtPosition);
        }

        predictedPosition = ClampWorldAndGround(predictedPosition);

        ApplyFollowOffset(
            predictedPosition,
            cameraMoveControllerActive ? forceCameraDuringScriptedMove : useForceCameraPosition);

        if (cameraMoveControllerActive && reachedDesired)
        {
            cameraMoveControllerActive = false;
        }
    }

    private Vector3 SanitizeCameraWorldPosition(Vector3 desiredWorldPosition)
    {
        return BuildSanitizeDiagnostics(desiredWorldPosition, GetCurrentCameraWorldPosition(), false).FinalSanitized;
    }

    private SanitizeDiagnostics BuildSanitizeDiagnostics(Vector3 desiredWorldPosition, Vector3 currentCameraPosition, bool includeSafeMove)
    {
        Vector3 lookAtPosition = GetCurrentLookAtWorldPosition();
        SanitizeDiagnostics diagnostics = new SanitizeDiagnostics
        {
            CurrentCamera = currentCameraPosition,
            RawTarget = desiredWorldPosition
        };

        Vector3 previous = desiredWorldPosition;
        Vector3 safePosition = desiredWorldPosition;
        if (enableRelativeClamp)
        {
            safePosition = ReplaceClampPosition(safePosition);
        }

        diagnostics.AfterRelativeClamp = safePosition;
        diagnostics.RelativeClampChanged = RegisterCorrection("relativeClamp", previous, safePosition, ref diagnostics);

        previous = safePosition;
        if (enableAngleConstraint)
        {
            safePosition = ApplyAngleConstraint(safePosition, lookAtPosition, 0f);
        }

        diagnostics.AfterAngleConstraint = safePosition;
        diagnostics.AngleConstraintChanged = RegisterCorrection("angleConstraint", previous, safePosition, ref diagnostics);

        previous = safePosition;
        if (includeSafeMove && enableSafeMove)
        {
            safePosition = SafeMove(currentCameraPosition, safePosition);
        }

        diagnostics.AfterSafeMove = safePosition;
        diagnostics.SafeMoveChanged = RegisterCorrection("safeMove", previous, safePosition, ref diagnostics);

        previous = safePosition;
        if (enableLineOfSight)
        {
            safePosition = EnsureLineOfSight(safePosition, lookAtPosition);
        }

        diagnostics.AfterLineOfSight = safePosition;
        diagnostics.LineOfSightChanged = RegisterCorrection("lineOfSight", previous, safePosition, ref diagnostics);

        previous = safePosition;
        safePosition = ClampWorldAndGround(safePosition);
        diagnostics.FinalSanitized = safePosition;
        diagnostics.FinalClampChanged = RegisterCorrection("worldGroundClamp", previous, safePosition, ref diagnostics);

        return diagnostics;
    }

    private bool RegisterCorrection(string layerName, Vector3 before, Vector3 after, ref SanitizeDiagnostics diagnostics)
    {
        float distance = Vector3.Distance(before, after);
        if (distance <= 0.001f)
        {
            return false;
        }

        if (distance > diagnostics.DominantCorrectionDistance)
        {
            diagnostics.DominantCorrectionDistance = distance;
            diagnostics.DominantCorrectionLayer = layerName;
        }

        return true;
    }

    private Vector3 SafeMove(Vector3 currentPosition, Vector3 nextPosition)
    {
        Vector3 clampedNext = ClampWorldAndGround(nextPosition);
        Vector3 travel = clampedNext - currentPosition;
        float distance = travel.magnitude;
        if (distance <= 0.001f)
        {
            return clampedNext;
        }

        Vector3 direction = travel / distance;
        if (!TrySphereCast(currentPosition, collisionRadius, direction, distance + collisionPadding, out RaycastHit hit))
        {
            return clampedNext;
        }

        float safeDistance = Mathf.Max(0f, hit.distance - collisionPadding);
        Vector3 corrected = currentPosition + direction * safeDistance + hit.normal * collisionPadding;
        return ClampWorldAndGround(corrected);
    }

    private Vector3 ApplyAngleConstraint(Vector3 cameraPos, Vector3 targetPos, float deltaTime)
    {
        Vector3 targetToCamera = cameraPos - targetPos;
        Vector3 horizontalOffset = Vector3.ProjectOnPlane(targetToCamera, Vector3.up);
        float horizontalDistance = horizontalOffset.magnitude;
        if (horizontalDistance < 0.001f)
        {
            Vector3 fallback = Vector3.ProjectOnPlane(-virtualCamera.transform.forward, Vector3.up);
            horizontalOffset = fallback.sqrMagnitude > 0.0001f ? fallback.normalized * minimumSubjectDistance : Vector3.back * minimumSubjectDistance;
            horizontalDistance = horizontalOffset.magnitude;
        }

        float pitch = Mathf.Atan2(targetToCamera.y, horizontalDistance) * Mathf.Rad2Deg;
        float clampedPitch = Mathf.Clamp(pitch, minimumPitchAngle, maximumPitchAngle);
        if (Mathf.Approximately(pitch, clampedPitch))
        {
            return cameraPos;
        }

        Vector3 corrected = targetPos + horizontalOffset.normalized * horizontalDistance;
        corrected.y = targetPos.y + Mathf.Tan(clampedPitch * Mathf.Deg2Rad) * horizontalDistance;

        float blend = deltaTime > 0f ? 1f - Mathf.Exp(-angleCorrectionSpeed * deltaTime) : 1f;
        return ClampWorldAndGround(Vector3.Lerp(cameraPos, corrected, Mathf.Clamp01(blend)));
    }

    private Vector3 ClampWorldAndGround(Vector3 position)
    {
        Vector3 clamped = position;
        clamped.x = Mathf.Clamp(clamped.x, arenaMinBounds.x, arenaMaxBounds.x);
        clamped.y = Mathf.Clamp(clamped.y, arenaMinBounds.y, arenaMaxBounds.y);
        clamped.z = Mathf.Clamp(clamped.z, arenaMinBounds.z, arenaMaxBounds.z);

        float floorY = arenaMinBounds.y;
        Vector3 rayOrigin = new Vector3(clamped.x, arenaMaxBounds.y + groundProbeHeight, clamped.z);
        float rayDistance = (arenaMaxBounds.y - arenaMinBounds.y) + groundProbeHeight + 5f;
        if (Physics.Raycast(rayOrigin, Vector3.down, out RaycastHit groundHit, rayDistance, collisionMask, QueryTriggerInteraction.Ignore))
        {
            floorY = Mathf.Max(floorY, groundHit.point.y + minimumGroundClearance);
        }

        clamped.y = Mathf.Clamp(clamped.y, floorY, arenaMaxBounds.y);
        return clamped;
    }

    private bool TrySphereCast(Vector3 origin, float radius, Vector3 direction, float distance, out RaycastHit bestHit)
    {
        bestHit = default(RaycastHit);
        int hitCount = Physics.SphereCastNonAlloc(origin, radius, direction, physicsHitBuffer, distance, collisionMask, QueryTriggerInteraction.Ignore);
        float closestDistance = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit hit = physicsHitBuffer[i];
            if (ShouldIgnoreHit(hit.collider) || hit.distance >= closestDistance)
            {
                continue;
            }

            closestDistance = hit.distance;
            bestHit = hit;
            found = true;
        }

        return found;
    }

    private bool TryRaycast(Vector3 origin, Vector3 direction, float distance, out RaycastHit bestHit)
    {
        bestHit = default(RaycastHit);
        int hitCount = Physics.RaycastNonAlloc(origin, direction, physicsHitBuffer, distance, collisionMask, QueryTriggerInteraction.Ignore);
        float closestDistance = float.PositiveInfinity;
        bool found = false;
        for (int i = 0; i < hitCount; i++)
        {
            RaycastHit hit = physicsHitBuffer[i];
            if (ShouldIgnoreHit(hit.collider) || hit.distance >= closestDistance)
            {
                continue;
            }

            closestDistance = hit.distance;
            bestHit = hit;
            found = true;
        }

        return found;
    }

    private bool ShouldIgnoreHit(Collider hitCollider)
    {
        if (hitCollider == null)
        {
            return true;
        }

        Transform hitTransform = hitCollider.transform;
        return hitTransform == trackingProxy
            || hitTransform == lookAtProxy
            || (boundSubject != null && (hitTransform == boundSubject || hitTransform.IsChildOf(boundSubject)))
            || (previousSubject != null && (hitTransform == previousSubject || hitTransform.IsChildOf(previousSubject)));
    }

    private void SnapFollowOffsetToWorldPosition(Vector3 worldPosition)
    {
        if (followComponent == null || trackingProxy == null)
        {
            return;
        }

        Vector3 safeWorldPosition = SanitizeCameraWorldPosition(worldPosition);
        Vector3 offset = safeWorldPosition - trackingProxy.position;
        if (offset.sqrMagnitude < 0.01f)
        {
            offset = virtualCamera.transform.rotation * defaultCameraLocalOffset;
            safeWorldPosition = SanitizeCameraWorldPosition(trackingProxy.position + offset);
        }

        ApplyFollowOffset(safeWorldPosition, true);
        desiredCameraWorldPosition = safeWorldPosition;
        hasDesiredCameraWorldPosition = true;
        cameraMoveControllerActive = false;
    }

    private void ApplyCameraWorldPosition(Vector3 desiredWorldPosition)
    {
        SetDesiredCameraWorldPosition(desiredWorldPosition, false);
    }

    private void SetDesiredCameraWorldPosition(Vector3 desiredWorldPosition, bool applyImmediately, bool alreadySanitized = false)
    {
        Vector3 safeWorldPosition = alreadySanitized
            ? ClampWorldAndGround(desiredWorldPosition)
            : SanitizeCameraWorldPosition(desiredWorldPosition);
        desiredCameraWorldPosition = safeWorldPosition;
        hasDesiredCameraWorldPosition = true;
        cameraMoveControllerActive = true;

        if (!applyImmediately)
        {
            return;
        }

        ApplyFollowOffset(safeWorldPosition, true);
        cameraMoveControllerActive = false;
    }

    private void ApplyFollowOffset(Vector3 safeWorldPosition, bool forceCameraPosition = false)
    {
        if (followComponent == null || trackingProxy == null)
        {
            return;
        }

        followComponent.FollowOffset = safeWorldPosition - trackingProxy.position;

        if ((forceCameraPosition || useForceCameraPosition) && virtualCamera != null)
        {
            virtualCamera.ForceCameraPosition(safeWorldPosition, virtualCamera.transform.rotation);
        }
    }

    private void ApplyComposition(Vector2 centeredScreenPosition)
    {
        ScreenComposerSettings composition = rotationComposer.Composition;
        composition.ScreenPosition = centeredScreenPosition;
        composition.Validate();
        rotationComposer.Composition = composition;
    }

    private Vector2 GetCurrentComposition01()
    {
        return rotationComposer.Composition.ScreenPosition + new Vector2(0.5f, 0.5f);
    }

    private Tween CreatePushPullTween(float signedIntensity, float duration)
    {
        if (activeInstruction != null && activeInstruction.UseLensPushPull)
        {
            float currentFov = virtualCamera.Lens.FieldOfView;
            float targetFov = Mathf.Clamp(currentFov - signedIntensity * zoomFovPerIntensity, fieldOfViewRange.x, fieldOfViewRange.y);
            return TweenFieldOfView(targetFov, duration);
        }

        Vector3 currentPosition = GetCurrentCameraWorldPosition();
        Vector3 lookPosition = GetCurrentLookAtWorldPosition();
        Vector3 forwardToSubject = lookPosition - currentPosition;
        if (forwardToSubject.sqrMagnitude < 0.0001f)
        {
            forwardToSubject = virtualCamera.transform.forward;
        }

        Vector3 desiredPosition = currentPosition + forwardToSubject.normalized * (signedIntensity * pushPullDistancePerIntensity);
        LogExecutor($"Plan PushPull signedIntensity={signedIntensity:F3} from={FormatVector(currentPosition)} lookAt={FormatVector(lookPosition)} rawTarget={FormatVector(desiredPosition)}");
        return TweenCameraWorldPosition(desiredPosition, duration, Ease.InOutSine);
    }

    private Tween CreatePanTiltTween(float intensity, float duration)
    {
        Vector2 direction = ResolvePlanarDirection(activeInstruction != null ? activeInstruction.Direction : Vector2.right, Vector2.right);
        Vector2 currentCentered = rotationComposer.Composition.ScreenPosition;
        Vector2 targetCentered = currentCentered + direction * (intensity * panScreenUnitsPerIntensity);
        targetCentered.x = Mathf.Clamp(targetCentered.x, -0.5f, 0.5f);
        targetCentered.y = Mathf.Clamp(targetCentered.y, -0.5f, 0.5f);
        return TweenCompositionCentered(targetCentered, duration);
    }

    private Tween CreateTrackTween(float intensity, float duration)
    {
        Vector2 direction = ResolvePlanarDirection(activeInstruction != null ? activeInstruction.Direction : Vector2.right, Vector2.right);
        Vector3 moveDirection = (virtualCamera.transform.right * direction.x) + (Vector3.up * direction.y);
        if (moveDirection.sqrMagnitude < 0.0001f)
        {
            moveDirection = virtualCamera.transform.right;
        }

        Vector3 desiredPosition = GetCurrentCameraWorldPosition() + moveDirection.normalized * (intensity * trackDistancePerIntensity);
        return TweenCameraWorldPosition(desiredPosition, duration, Ease.InOutSine);
    }

    private Tween CreateFollowTween(float intensity, float duration)
    {
        float tightness = activeInstruction != null ? activeInstruction.FollowTightness : Mathf.Clamp01(Mathf.Abs(intensity));
        float rampDuration = Mathf.Min(duration * 0.35f, 0.45f);

        Sequence sequence = DOTween.Sequence().SetUpdate(UpdateType.Late).SetTarget(this);
        Tween dampingTween = TweenFollowDamping(tightness, rampDuration);
        if (dampingTween != null)
        {
            sequence.Append(dampingTween);
        }

        float holdDuration = Mathf.Max(0.01f, duration - rampDuration);
        sequence.AppendInterval(holdDuration);

        if (activeInstruction != null && !activeInstruction.KeepFollowAfterCompletion)
        {
            sequence.Append(TweenFollowDamping(0.5f, 0.25f));
        }

        return sequence;
    }

    private Tween CreateSinkTween(float intensity, float duration)
    {
        Vector3 desiredPosition = GetCurrentCameraWorldPosition() + (Vector3.up * (intensity * sinkDistancePerIntensity));
        LogExecutor($"Plan Sink intensity={intensity:F3} rawTarget={FormatVector(desiredPosition)}");
        return TweenCameraWorldPosition(desiredPosition, duration, Ease.InOutSine);
    }

    private Tween CreateWhipPanTween(float intensity, float duration)
    {
        Quaternion startRotation = virtualCamera.transform.rotation;
        Vector3 cameraPosition = GetCurrentCameraWorldPosition();
        Vector3 lookTarget = GetCurrentLookAtWorldPosition();
        Vector3 toTarget = lookTarget - cameraPosition;
        if (toTarget.sqrMagnitude < 0.0001f)
        {
            toTarget = startRotation * Vector3.forward;
        }

        Quaternion finalRotation = Quaternion.LookRotation(toTarget.normalized, Vector3.up);

        Vector2 direction = ResolvePlanarDirection(activeInstruction != null ? activeInstruction.Direction : Vector2.right, Vector2.right);
        bool useVerticalAxis = Mathf.Abs(direction.y) > Mathf.Abs(direction.x);
        Vector3 axis = useVerticalAxis ? virtualCamera.transform.right : Vector3.up;
        float dominantSign = useVerticalAxis ? Mathf.Sign(direction.y) : Mathf.Sign(direction.x);
        if (Mathf.Approximately(dominantSign, 0f))
        {
            dominantSign = 1f;
        }

        float overshootDegrees = whipExtraDegreesPerIntensity * Mathf.Max(1f, Mathf.Abs(intensity));
        Quaternion overshootRotation = Quaternion.AngleAxis(dominantSign * overshootDegrees, axis) * finalRotation;

        Sequence sequence = DOTween.Sequence().SetUpdate(UpdateType.Late).SetTarget(this);
        sequence.AppendCallback(() =>
        {
            rotationComposer.enabled = false;
            ToggleMotionBlur(true);
        });

        float firstDuration = Mathf.Max(0.01f, duration * 0.7f);
        float secondDuration = Mathf.Max(0.01f, duration - firstDuration);

        sequence.Append(virtualCamera.transform.DORotateQuaternion(overshootRotation, firstDuration).SetEase(Ease.OutExpo));
        sequence.Append(virtualCamera.transform.DORotateQuaternion(finalRotation, secondDuration).SetEase(Ease.OutSine));

        sequence.AppendCallback(() =>
        {
            ToggleMotionBlur(false);
            rotationComposer.enabled = true;
            virtualCamera.ForceCameraPosition(virtualCamera.transform.position, finalRotation);
        });

        return sequence;
    }

    private Tween TweenCameraWorldPosition(Vector3 targetWorldPosition, float duration, Ease ease)
    {
        cameraMoveStartWorldPosition = GetCurrentCameraWorldPosition();
        instructionRawTargetWorldPosition = targetWorldPosition;
        instructionSanitizeDiagnostics = BuildSanitizeDiagnostics(targetWorldPosition, cameraMoveStartWorldPosition, true);
        instructionSanitizedTargetWorldPosition = instructionSanitizeDiagnostics.FinalSanitized;
        cameraMoveTargetWorldPosition = instructionSanitizedTargetWorldPosition;
        hasInstructionMoveTarget = true;
        cameraMoveProgress = 0f;
        LogSanitizeDiagnostics("PlanMove", instructionSanitizeDiagnostics, duration);

        if (duration <= 0f)
        {
            SetDesiredCameraWorldPosition(cameraMoveTargetWorldPosition, true, true);
            return null;
        }

        return DOTween
            .To(() => cameraMoveProgress, value =>
            {
                cameraMoveProgress = value;
                Vector3 desired = Vector3.Lerp(cameraMoveStartWorldPosition, cameraMoveTargetWorldPosition, value);
                if (value >= 0.999f)
                {
                    SetDesiredCameraWorldPosition(cameraMoveTargetWorldPosition, true, true);
                }
                else
                {
                    SetDesiredCameraWorldPosition(desired, false, true);
                }
            }, 1f, duration)
            .OnComplete(() => SetDesiredCameraWorldPosition(cameraMoveTargetWorldPosition, true, true))
            .SetEase(ease)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this);
    }

    private Tween TweenCompositionCentered(Vector2 centeredTarget, float duration)
    {
        if (duration <= 0f)
        {
            ApplyComposition(centeredTarget);
            return null;
        }

        compositionTween?.Kill();
        compositionTweenValue = rotationComposer.Composition.ScreenPosition;
        compositionTween = DOTween
            .To(() => compositionTweenValue, value =>
            {
                compositionTweenValue = value;
                ApplyComposition(value);
            }, centeredTarget, duration)
            .SetEase(Ease.InOutSine)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this);

        return compositionTween;
    }

    private Tween TweenFieldOfView(float targetFov, float duration)
    {
        if (duration <= 0f)
        {
            LensSettings lens = virtualCamera.Lens;
            lens.FieldOfView = targetFov;
            virtualCamera.Lens = lens;
            return null;
        }

        float fovValue = virtualCamera.Lens.FieldOfView;
        return DOTween
            .To(() => fovValue, value =>
            {
                fovValue = value;
                LensSettings lens = virtualCamera.Lens;
                lens.FieldOfView = Mathf.Clamp(value, fieldOfViewRange.x, fieldOfViewRange.y);
                virtualCamera.Lens = lens;
            }, targetFov, duration)
            .SetEase(Ease.InOutSine)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this);
    }

    private Tween TweenFollowDamping(float tightness, float duration)
    {
        if (followComponent == null)
        {
            return null;
        }

        TrackerSettings trackerSettings = followComponent.TrackerSettings;
        trackerSettings.PositionDamping = Vector3.zero;
        trackerSettings.BindingMode = BindingMode.WorldSpace;
        followComponent.TrackerSettings = trackerSettings;

        float targetTightness = Mathf.Clamp01(tightness);
        if (duration <= 0f)
        {
            externalFollowTightness = targetTightness;
            return null;
        }

        followTightnessTweenValue = externalFollowTightness;
        return DOTween
            .To(() => followTightnessTweenValue, value =>
            {
                followTightnessTweenValue = value;
                externalFollowTightness = Mathf.Clamp01(value);
                TrackerSettings settings = followComponent.TrackerSettings;
                settings.BindingMode = BindingMode.WorldSpace;
                settings.PositionDamping = Vector3.zero;
                followComponent.TrackerSettings = settings;
            }, targetTightness, duration)
            .SetEase(Ease.OutSine)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this);
    }

    private void ToggleMotionBlur(bool enabled)
    {
        MotionBlurStateChanged?.Invoke(enabled);

        if (motionBlurComponent == null)
        {
            return;
        }

        motionBlurTween?.Kill();
        motionBlurTweenValue = motionBlurComponent.intensity.value;
        float targetIntensity = enabled ? whipBlurIntensity : cachedMotionBlurIntensity;
        float tweenDuration = enabled ? 0.05f : 0.12f;

        motionBlurComponent.mode.value = whipBlurMode;
        motionBlurComponent.quality.value = whipBlurQuality;

        motionBlurTween = DOTween
            .To(() => motionBlurTweenValue, value =>
            {
                motionBlurTweenValue = value;
                motionBlurComponent.intensity.value = value;
            }, targetIntensity, tweenDuration)
            .SetEase(Ease.OutSine)
            .SetUpdate(UpdateType.Late)
            .SetTarget(this);
    }

    private Vector2 ResolvePlanarDirection(Vector2 rawDirection, Vector2 fallback)
    {
        if (rawDirection.sqrMagnitude < 0.0001f)
        {
            return fallback;
        }

        return rawDirection.normalized;
    }

    private Vector3 GetCurrentCameraWorldPosition()
    {
        if (virtualCamera != null)
        {
            return virtualCamera.transform.position;
        }

        return transform.position;
    }

    private Vector3 GetCurrentLookAtWorldPosition()
    {
        if (lookAtProxy != null)
        {
            return lookAtProxy.position;
        }

        return GetCurrentCameraWorldPosition() + transform.forward * 5f;
    }

    private void KillRuntimeTweens()
    {
        activeTween?.Kill();
        compositionTween?.Kill();
        subjectBlendTween?.Kill();

        if (rotationComposer != null)
        {
            rotationComposer.enabled = true;
        }

        ToggleMotionBlur(false);
        IsBusy = false;
    }

    private void MarkBusy(Tween tween)
    {
        if (tween == null)
        {
            IsBusy = false;
            return;
        }

        IsBusy = true;
        activeTween = tween;
        tween.OnComplete(() =>
        {
            LogInstructionComplete("Complete");
            IsBusy = false;
            activeTween = null;
        });
        tween.OnKill(() =>
        {
            if (activeTween == tween)
            {
                LogInstructionComplete("Kill");
                IsBusy = false;
                activeTween = null;
            }
        });
    }

    private void LogInstructionComplete(string eventName)
    {
        Vector3 finalPosition = GetCurrentCameraWorldPosition();
        float movedDistance = Vector3.Distance(instructionStartCameraPosition, finalPosition);
        float rawDistance = hasInstructionMoveTarget
            ? Vector3.Distance(instructionStartCameraPosition, instructionRawTargetWorldPosition)
            : 0f;
        float sanitizedDistance = hasInstructionMoveTarget
            ? Vector3.Distance(instructionStartCameraPosition, instructionSanitizedTargetWorldPosition)
            : 0f;
        string targetInfo = hasInstructionMoveTarget
            ? $" rawTarget={FormatVector(instructionRawTargetWorldPosition)} sanitizedTarget={FormatVector(instructionSanitizedTargetWorldPosition)} targetDelta={Vector3.Distance(finalPosition, instructionSanitizedTargetWorldPosition):F3}"
            : string.Empty;

        LogExecutor($"{eventName} {activeInstruction?.MovementType} start={FormatVector(instructionStartCameraPosition)} final={FormatVector(finalPosition)} moved={movedDistance:F3}{targetInfo}");

        if (hasInstructionMoveTarget && Vector3.Distance(finalPosition, instructionSanitizedTargetWorldPosition) > 0.15f)
        {
            Debug.LogWarning(
                "Tween completed but camera did not reach sanitized target. Check forceCameraDuringScriptedMove / live CinemachineBrain / another script overriding camera.",
                this);
        }

        if (hasInstructionMoveTarget && (sanitizedDistance > rawDistance * 3f || movedDistance < 0.05f))
        {
            Debug.LogWarning(
                $"CameraExecutor suspicious movement: rawDistance={rawDistance:F3}, sanitizedDistance={sanitizedDistance:F3}, movedDistance={movedDistance:F3}, " +
                $"dominantClampLayer={GetDominantCorrectionLayer(instructionSanitizeDiagnostics)}. " +
                $"relativeClampChanged={instructionSanitizeDiagnostics.RelativeClampChanged}, " +
                $"angleConstraintChanged={instructionSanitizeDiagnostics.AngleConstraintChanged}, " +
                $"safeMoveChanged={instructionSanitizeDiagnostics.SafeMoveChanged}, " +
                $"lineOfSightChanged={instructionSanitizeDiagnostics.LineOfSightChanged}, " +
                $"worldGroundClampChanged={instructionSanitizeDiagnostics.FinalClampChanged}. " +
                "If movedDistance is near zero while sanitizedDistance is valid, check whether this CinemachineCamera is the live camera or another component overwrote it.",
                this);
        }
    }

    private void SnapToValidRangeBeforeFirstInstructionIfNeeded(Transform subject)
    {
        if (!snapToValidRangeBeforeFirstInstruction || hasExecutedAnyInstruction || subject == null)
        {
            return;
        }

        Vector3 lookAtPosition = GetCurrentLookAtWorldPosition();
        Vector3 currentPosition = GetCurrentCameraWorldPosition();
        float subjectDistance = Vector3.Distance(currentPosition, lookAtPosition);
        if (subjectDistance <= maximumSubjectDistance)
        {
            return;
        }

        Vector3 fallbackPosition = lookAtPosition + subject.rotation * defaultCameraLocalOffset;
        SanitizeDiagnostics diagnostics = BuildSanitizeDiagnostics(fallbackPosition, currentPosition, false);
        Vector3 validPosition = diagnostics.FinalSanitized;

        SnapFollowOffsetToWorldPosition(validPosition);
        desiredCameraWorldPosition = validPosition;
        hasDesiredCameraWorldPosition = true;
        cameraMoveControllerActive = false;

        Debug.LogWarning(
            $"CameraExecutor snapped before first instruction because camera-subject distance {subjectDistance:F3} exceeded maximumSubjectDistance {maximumSubjectDistance:F3}. " +
            $"fallback={FormatVector(fallbackPosition)} final={FormatVector(validPosition)} dominantClampLayer={GetDominantCorrectionLayer(diagnostics)}. " +
            "This prevents the first Push/Pull/Sink command from being consumed by a large safety correction.",
            this);
    }

    private void LogSanitizeDiagnostics(string label, SanitizeDiagnostics diagnostics, float duration)
    {
        if (!logExecutorDiagnostics)
        {
            return;
        }

        LogExecutor(
            $"{label} duration={duration:F2} current={FormatVector(diagnostics.CurrentCamera)} " +
            $"rawTarget={FormatVector(diagnostics.RawTarget)} dRaw={DistanceFromCurrent(diagnostics, diagnostics.RawTarget):F3} " +
            $"afterRelativeClamp={FormatVector(diagnostics.AfterRelativeClamp)} dRelative={DistanceFromCurrent(diagnostics, diagnostics.AfterRelativeClamp):F3} " +
            $"afterAngleConstraint={FormatVector(diagnostics.AfterAngleConstraint)} dAngle={DistanceFromCurrent(diagnostics, diagnostics.AfterAngleConstraint):F3} " +
            $"afterSafeMove={FormatVector(diagnostics.AfterSafeMove)} dSafe={DistanceFromCurrent(diagnostics, diagnostics.AfterSafeMove):F3} " +
            $"afterLineOfSight={FormatVector(diagnostics.AfterLineOfSight)} dLineOfSight={DistanceFromCurrent(diagnostics, diagnostics.AfterLineOfSight):F3} " +
            $"finalSanitized={FormatVector(diagnostics.FinalSanitized)} dFinal={DistanceFromCurrent(diagnostics, diagnostics.FinalSanitized):F3} " +
            $"dominantClampLayer={GetDominantCorrectionLayer(diagnostics)}");
    }

    private float DistanceFromCurrent(SanitizeDiagnostics diagnostics, Vector3 position)
    {
        return Vector3.Distance(diagnostics.CurrentCamera, position);
    }

    private string GetDominantCorrectionLayer(SanitizeDiagnostics diagnostics)
    {
        return string.IsNullOrEmpty(diagnostics.DominantCorrectionLayer)
            ? "none"
            : $"{diagnostics.DominantCorrectionLayer}({diagnostics.DominantCorrectionDistance:F3})";
    }

    private void LogExecutor(string message)
    {
        if (!logExecutorDiagnostics)
        {
            return;
        }

        Debug.Log($"[CameraExecutor] {message}", this);
    }

    private string FormatVector(Vector3 value)
    {
        return $"({value.x:F2}, {value.y:F2}, {value.z:F2})";
    }
}
