using Godot;

namespace FactoryOptimizer.Godot.Viewport;

/// <summary>
/// Controlador de câmera estilo Roblox Studio / Unity para Desktop e Celular (Multi-Touch):
/// - 3D Botão Direito (RMB): olhar livre no próprio eixo + voo WASD na direção da câmera + Q/E vertical + Roda ajusta velocidade.
/// - 3D Alt + Botão Esquerdo: orbitar ao redor do alvo.
/// - Botão do Meio (MMB): pan no plano da tela (3D) ou XZ (2D).
/// - Roda do mouse (fora do RMB): zoom suave na direção do cursor.
/// - Pitch livre entre -89° e +89° para inspecionar por baixo de estruturas elevadas.
/// </summary>
public partial class OrbitCameraController : Camera3D
{
    private const float MinPitchRad = -89f * Mathf.Pi / 180f;
    private const float MaxPitchRad = 89f * Mathf.Pi / 180f;
    private const float FocusAnimDuration = 0.18f;

    public Vector3 Target { get; set; } = new(6f, 0f, 6f);
    public float Distance { get; set; } = 18f;
    public float YawRadians { get; set; } = Mathf.DegToRad(35f);
    public float PitchRadians { get; set; } = Mathf.DegToRad(48f);
    public bool Is2DMode { get; private set; }
    public float FlySpeedMultiplier => _flySpeedMultiplier;
    public bool IsDragging => _rightButtonHeld || _middleButtonHeld || _altLeftHeld;
    public int ActiveTouchCount => _activeTouches.Count;

    public event Action<Vector2, bool>? ScreenTapped;
    public event Action<float>? FlySpeedChanged;
    public event Action<Vector2>? PointerMoved;

    private bool _rightButtonHeld;
    private bool _middleButtonHeld;
    private bool _altLeftHeld;
    private bool _isMouseCaptured;
    private Vector2 _capturedWindowMousePos;
    private float _flySpeedMultiplier = 1f;

    private bool _leftPressed;
    private Vector2 _leftPressPos;

    // Interpolação suave para foco (F / guia de montagem) e snap cardinal do gizmo.
    private bool _animating;
    private float _animElapsed;
    private Vector3 _animStartTarget;
    private Vector3 _animEndTarget;
    private float _animStartDist;
    private float _animEndDist;
    private float _animStartYaw;
    private float _animEndYaw;
    private float _animStartPitch;
    private float _animEndPitch;

    // Estado Multi-Touch (Android / iOS)
    private readonly Dictionary<int, Vector2> _activeTouches = new();
    private Vector2 _singleTouchStartPos;
    private bool _singleTouchMoved;
    private float _previousPinchDistance;

    public override void _Ready()
    {
        Current = true;
        Near = 0.1f;
        Far = 1000f;
        // Toda entrada chega via MainApp já convertida para coordenadas locais do SubViewport.
        SetProcessInput(false);
        SetProcessUnhandledInput(false);
        UpdateCameraTransform();
    }

    public override void _Notification(int what)
    {
        // Garante que Alt+Tab ou saída de foco nunca deixem o cursor preso.
        if (what == MainLoop.NotificationApplicationFocusOut)
            ForceReleaseAllMouseDrags();
    }

    public override void _Process(double delta)
    {
        // Sincronização defensiva caso o SO tenha perdido o evento de soltura.
        if (_rightButtonHeld && !Input.IsMouseButtonPressed(MouseButton.Right))
            _rightButtonHeld = false;
        if (_middleButtonHeld && !Input.IsMouseButtonPressed(MouseButton.Middle))
            _middleButtonHeld = false;
        if (_altLeftHeld && !Input.IsMouseButtonPressed(MouseButton.Left))
            _altLeftHeld = false;

        if (_isMouseCaptured && !_rightButtonHeld && !_middleButtonHeld && !_altLeftHeld)
            ReleaseMouseCapture();

        if (_animating)
        {
            _animElapsed += (float)delta;
            float t = Mathf.Clamp(_animElapsed / FocusAnimDuration, 0f, 1f);
            float ease = 1f - Mathf.Pow(1f - t, 3f);
            Target = _animStartTarget.Lerp(_animEndTarget, ease);
            Distance = Mathf.Lerp(_animStartDist, _animEndDist, ease);
            YawRadians = Mathf.LerpAngle(_animStartYaw, _animEndYaw, ease);
            PitchRadians = Mathf.Lerp(_animStartPitch, _animEndPitch, ease);
            UpdateCameraTransform();
            if (t >= 1f) _animating = false;
        }

        var focused = GetTree()?.Root.GuiGetFocusOwner();
        if (focused is LineEdit or TextEdit)
            return;

        if (Input.IsKeyPressed(Key.Ctrl))
            return;

        float forwardInput = (Input.IsKeyPressed(Key.W) ? 1f : 0f) - (Input.IsKeyPressed(Key.S) ? 1f : 0f);
        float rightInput   = (Input.IsKeyPressed(Key.D) ? 1f : 0f) - (Input.IsKeyPressed(Key.A) ? 1f : 0f);
        float upInput      = !Is2DMode ? ((Input.IsKeyPressed(Key.E) ? 1f : 0f) - (Input.IsKeyPressed(Key.Q) ? 1f : 0f)) : 0f;

        if (Mathf.IsZeroApprox(forwardInput) && Mathf.IsZeroApprox(rightInput) && Mathf.IsZeroApprox(upInput))
            return;

        _animating = false;

        Vector3 forwardDir;
        Vector3 rightDir;

        if (Is2DMode)
        {
            forwardDir = Vector3.Forward;
            rightDir = Vector3.Right;
        }
        else if (_rightButtonHeld)
        {
            // No modo fly-cam (RMB), WASD voa exatamente na direção para onde a câmera olha.
            forwardDir = (-GlobalTransform.Basis.Z).Normalized();
            rightDir = GlobalTransform.Basis.X.Normalized();
        }
        else
        {
            forwardDir = new Vector3(-GlobalTransform.Basis.Z.X, 0f, -GlobalTransform.Basis.Z.Z);
            forwardDir = forwardDir.LengthSquared() > 1e-5f ? forwardDir.Normalized() : Vector3.Forward;

            rightDir = new Vector3(GlobalTransform.Basis.X.X, 0f, GlobalTransform.Basis.X.Z);
            rightDir = rightDir.LengthSquared() > 1e-5f ? rightDir.Normalized() : Vector3.Right;
        }

        var moveDir = forwardDir * forwardInput + rightDir * rightInput + Vector3.Up * upInput;
        if (moveDir.LengthSquared() > 1e-6f)
            moveDir = moveDir.Normalized();

        float speed = Mathf.Max(6f, Distance * 0.85f) * _flySpeedMultiplier;
        if (Input.IsKeyPressed(Key.Shift))
            speed *= 2.5f;
        else if (Input.IsKeyPressed(Key.Alt))
            speed *= 0.35f;

        Target += moveDir * (speed * (float)delta);
        UpdateCameraTransform();
    }

    public void FocusOn(Vector3 center, float radius, bool smooth = false)
    {
        float nextDist = Mathf.Max(4f, radius * 2.2f);
        if (!smooth)
        {
            _animating = false;
            Target = center;
            Distance = nextDist;
            UpdateCameraTransform();
            return;
        }

        StartAnimation(center, nextDist, YawRadians, PitchRadians);
    }

    /// <summary>Alinha a câmera a um ângulo cardinal (passe NaN em yawDegrees para preservar o yaw atual).</summary>
    public void SnapOrientation(float yawDegrees, float pitchDegrees, bool smooth = true)
    {
        float nextYaw = float.IsNaN(yawDegrees) ? YawRadians : Mathf.DegToRad(yawDegrees);
        float nextPitch = Mathf.Clamp(Mathf.DegToRad(pitchDegrees), MinPitchRad, MaxPitchRad);
        if (!smooth)
        {
            _animating = false;
            YawRadians = nextYaw;
            PitchRadians = nextPitch;
            UpdateCameraTransform();
            return;
        }

        StartAnimation(Target, Distance, nextYaw, nextPitch);
    }

    private void StartAnimation(Vector3 endTarget, float endDist, float endYaw, float endPitch)
    {
        _animStartTarget = Target;
        _animEndTarget = endTarget;
        _animStartDist = Distance;
        _animEndDist = endDist;
        _animStartYaw = YawRadians;
        _animEndYaw = endYaw;
        _animStartPitch = PitchRadians;
        _animEndPitch = endPitch;
        _animElapsed = 0f;
        _animating = true;
    }

    public void Set2DMode(bool enable2D)
    {
        _animating = false;
        Is2DMode = enable2D;
        Projection = enable2D ? ProjectionType.Orthogonal : ProjectionType.Perspective;
        UpdateCameraTransform();
    }

    public void ResetFlySpeed()
    {
        _flySpeedMultiplier = 1f;
        FlySpeedChanged?.Invoke(_flySpeedMultiplier);
    }

    /// <summary>
    /// Processa solturas e movimento capturado vindos do viewport raiz:
    /// evita que o cursor trave na borda do monitor ou seja interrompido ao passar sobre o HUD.
    /// </summary>
    public bool HandleRootInput(InputEvent @event)
    {
        if (@event is InputEventKey key && key.Pressed && key.Keycode == Key.Escape && _isMouseCaptured)
        {
            ForceReleaseAllMouseDrags();
            return true;
        }

        if (@event is InputEventMouseButton mb)
        {
            // Roda do mouse enquanto segura RMB no 3D ajusta a velocidade de voo (estilo Unity/Roblox Studio).
            if (_rightButtonHeld && !Is2DMode && mb.Pressed &&
                mb.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
            {
                float factor = mb.ButtonIndex == MouseButton.WheelUp ? 1.2f : (1f / 1.2f);
                _flySpeedMultiplier = Mathf.Clamp(_flySpeedMultiplier * factor, 0.2f, 8.0f);
                FlySpeedChanged?.Invoke(_flySpeedMultiplier);
                return true;
            }

            if (!mb.Pressed)
            {
                if (mb.ButtonIndex == MouseButton.Right)
                {
                    _rightButtonHeld = false;
                    if (!_middleButtonHeld && !_altLeftHeld) ReleaseMouseCapture();
                }
                else if (mb.ButtonIndex == MouseButton.Middle)
                {
                    _middleButtonHeld = false;
                    if (!_rightButtonHeld && !_altLeftHeld) ReleaseMouseCapture();
                }
                else if (mb.ButtonIndex == MouseButton.Left)
                {
                    if (_altLeftHeld)
                    {
                        _altLeftHeld = false;
                        _leftPressed = false;
                        if (!_rightButtonHeld && !_middleButtonHeld) ReleaseMouseCapture();
                        return true;
                    }
                    // Evita clique fantasma caso o usuário solte o botão fora do mapa.
                    _leftPressed = false;
                }
            }
            return false;
        }

        if (_isMouseCaptured && @event is InputEventMouseMotion mm)
        {
            ApplyCapturedMouseMotion(mm);
            return true;
        }
        return false;
    }

    public void HandleRootUnhandledInput(InputEvent @event, Vector2 localPos)
    {
        switch (@event)
        {
            case InputEventMouseButton mb:
                HandleMouseButton(mb, localPos);
                break;
            case InputEventMouseMotion mm when !_isMouseCaptured:
                if (_rightButtonHeld || _middleButtonHeld || _altLeftHeld)
                    ApplyCapturedMouseMotion(mm);
                else
                    PointerMoved?.Invoke(localPos);
                break;
            case InputEventScreenTouch st:
                HandleScreenTouch(st, localPos);
                break;
            case InputEventScreenDrag sd:
                HandleScreenDrag(sd, localPos);
                break;
            case InputEventMagnifyGesture mg:
                _animating = false;
                Distance = Mathf.Max(0.5f, Distance / Mathf.Max(0.2f, mg.Factor));
                UpdateCameraTransform();
                break;
        }
    }

    private void HandleMouseButton(InputEventMouseButton mb, Vector2 localPos)
    {
        if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
        {
            ZoomTowardCursor(localPos, 0.86f);
            return;
        }

        if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
        {
            ZoomTowardCursor(localPos, 1.16f);
            return;
        }

        if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
        {
            _animating = false;
            _rightButtonHeld = true;
            BeginMouseCapture();
        }
        else if (mb.ButtonIndex == MouseButton.Middle && mb.Pressed)
        {
            _animating = false;
            _middleButtonHeld = true;
            BeginMouseCapture();
        }
        else if (mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed && !Is2DMode && (mb.AltPressed || Input.IsKeyPressed(Key.Alt)))
            {
                _animating = false;
                _altLeftHeld = true;
                _leftPressed = false;
                BeginMouseCapture();
                return;
            }

            if (mb.Pressed)
            {
                _leftPressed = true;
                _leftPressPos = localPos;
            }
            else if (_leftPressed)
            {
                _leftPressed = false;
                if (localPos.DistanceTo(_leftPressPos) < 10f)
                    ScreenTapped?.Invoke(localPos, mb.IsCommandOrControlPressed());
            }
        }
    }

    private void ZoomTowardCursor(Vector2 localPos, float scaleFactor)
    {
        _animating = false;
        float prevDist = Distance;
        float nextDist = Mathf.Clamp(prevDist * scaleFactor, 0.5f, 400f);

        // Projeta no plano perpendicular à câmera passando pelo Target: funciona inclusive olhando
        // para cima, de lado ou em modo ortogonal 2D (sem salto nem falha do plano horizontal).
        var rayOrigin = ProjectRayOrigin(localPos);
        var rayDir = ProjectRayNormal(localPos);
        var forward = (-GlobalTransform.Basis.Z).Normalized();
        float denom = rayDir.Dot(forward);
        if (Mathf.Abs(denom) > 1e-4f)
        {
            float t = (Target - rayOrigin).Dot(forward) / denom;
            if (t > 0f)
            {
                var hit = rayOrigin + rayDir * t;
                var delta = hit - Target;
                float maxShift = prevDist * 1.5f;
                if (delta.Length() > maxShift)
                    delta = delta.Normalized() * maxShift;

                float ratio = 1f - (nextDist / prevDist);
                Target += delta * ratio;
            }
        }

        Distance = nextDist;
        UpdateCameraTransform();
    }

    private void BeginMouseCapture()
    {
        if (_isMouseCaptured) return;
        _capturedWindowMousePos = GetTree()?.Root.GetMousePosition() ?? Vector2.Zero;
        _isMouseCaptured = true;
        Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    private void ReleaseMouseCapture()
    {
        if (!_isMouseCaptured) return;
        _isMouseCaptured = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        GetTree()?.Root.WarpMouse(_capturedWindowMousePos);
    }

    private void ForceReleaseAllMouseDrags()
    {
        _rightButtonHeld = false;
        _middleButtonHeld = false;
        _altLeftHeld = false;
        ReleaseMouseCapture();
    }

    private void ApplyCapturedMouseMotion(InputEventMouseMotion mm)
    {
        if (_middleButtonHeld || (_rightButtonHeld && Is2DMode))
        {
            PanByScreenDelta(mm.Relative);
            UpdateCameraTransform();
        }
        else if (_altLeftHeld && !Is2DMode)
        {
            // Alt + LMB orbita em torno do alvo fixo (padrão Unity).
            YawRadians -= mm.Relative.X * 0.0065f;
            PitchRadians = Mathf.Clamp(PitchRadians + mm.Relative.Y * 0.0065f, MinPitchRad, MaxPitchRad);
            UpdateCameraTransform();
        }
        else if (_rightButtonHeld && !Is2DMode)
        {
            // RMB gira a câmera no próprio eixo mantendo a posição ocular (padrão Roblox Studio / Unity fly-cam).
            Vector3 eyePos = GlobalPosition;
            YawRadians -= mm.Relative.X * 0.0065f;
            PitchRadians = Mathf.Clamp(PitchRadians + mm.Relative.Y * 0.0065f, MinPitchRad, MaxPitchRad);
            float cosPitch = Mathf.Cos(PitchRadians);
            var forward = new Vector3(
                -cosPitch * Mathf.Sin(YawRadians),
                -Mathf.Sin(PitchRadians),
                -cosPitch * Mathf.Cos(YawRadians));
            Target = eyePos + forward * Distance;
            UpdateCameraTransform();
        }
    }

    private void HandleScreenTouch(InputEventScreenTouch st, Vector2 localPos)
    {
        if (st.Pressed)
        {
            _animating = false;
            _activeTouches[st.Index] = localPos;
            if (_activeTouches.Count == 1)
            {
                _singleTouchStartPos = localPos;
                _singleTouchMoved = false;
            }
            else if (_activeTouches.Count == 2)
            {
                _previousPinchDistance = GetTwoFingerDistance();
                _singleTouchMoved = true;
            }
        }
        else
        {
            if (_activeTouches.Count == 1 && !_singleTouchMoved && localPos.DistanceTo(_singleTouchStartPos) < 18f)
                ScreenTapped?.Invoke(localPos, false);

            _activeTouches.Remove(st.Index);
            if (_activeTouches.Count < 2)
                _previousPinchDistance = 0f;
        }
    }

    private void HandleScreenDrag(InputEventScreenDrag sd, Vector2 localPos)
    {
        _animating = false;
        _activeTouches[sd.Index] = localPos;

        if (_activeTouches.Count == 1)
        {
            if (localPos.DistanceTo(_singleTouchStartPos) > 12f)
                _singleTouchMoved = true;

            if (Is2DMode)
                PanByScreenDelta(sd.Relative);
            else
            {
                YawRadians -= sd.Relative.X * 0.007f;
                PitchRadians = Mathf.Clamp(PitchRadians + sd.Relative.Y * 0.007f, MinPitchRad, MaxPitchRad);
            }
            UpdateCameraTransform();
        }
        else if (_activeTouches.Count == 2)
        {
            float currentDist = GetTwoFingerDistance();
            if (_previousPinchDistance > 1f && currentDist > 1f)
                Distance = Mathf.Max(0.5f, Distance * (_previousPinchDistance / currentDist));

            _previousPinchDistance = currentDist;
            PanByScreenDelta(sd.Relative * 0.5f);
            UpdateCameraTransform();
        }
    }

    private float GetTwoFingerDistance()
    {
        var points = _activeTouches.Values.ToArray();
        return points.Length >= 2 ? points[0].DistanceTo(points[1]) : 0f;
    }

    private void PanByScreenDelta(Vector2 delta)
    {
        float panSpeed = Mathf.Max(0.01f, Distance * 0.0022f);
        if (Is2DMode)
        {
            Target -= Vector3.Right * (delta.X * panSpeed);
            Target += Vector3.Forward * (delta.Y * panSpeed);
            return;
        }

        // Em 3D, pan segue o plano da tela (X e Y da câmera) para inspecionar fachadas e andares sem descer ao chão.
        Vector3 right = GlobalTransform.Basis.X.Normalized();
        Vector3 up = GlobalTransform.Basis.Y.Normalized();
        Target -= right * (delta.X * panSpeed);
        Target += up * (delta.Y * panSpeed);
    }

    public void UpdateCameraTransform()
    {
        Far = Mathf.Max(600f, Distance * 8f);
        // Com SubViewport dedicado, o centro óptico coincide sempre com a área visível do mapa.
        HOffset = 0f;
        VOffset = 0f;

        if (Is2DMode)
        {
            Size = Mathf.Max(1.5f, Distance * 1.1f);
            float camHeight = Mathf.Max(80f, Distance * 1.5f);
            LookAtFromPosition(Target + new Vector3(0f, camHeight, 0.001f), Target, Vector3.Forward);
            return;
        }

        float cosPitch = Mathf.Cos(PitchRadians);
        var offset = new Vector3(
            Distance * cosPitch * Mathf.Sin(YawRadians),
            Distance * Mathf.Sin(PitchRadians),
            Distance * cosPitch * Mathf.Cos(YawRadians));

        LookAtFromPosition(Target + offset, Target, Vector3.Up);
    }
}
