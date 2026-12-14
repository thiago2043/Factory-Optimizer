using Godot;

namespace FactoryOptimizer.Godot.Viewport;

/// <summary>
/// Controlador de câmera infinita para Desktop (Mouse Capture + WASD/QE) e Celular (Multi-Touch).
/// - Ao segurar Botão Direito ou Botão do Meio, o cursor é travado (Captured) na posição do clique
///   permitindo girar ou fazer pan infinitamente sem bater nas bordas do monitor.
/// - Ao soltar o botão (ou perder foco/pressionar Esc), o cursor volta visível na mesma posição.
/// </summary>
public partial class OrbitCameraController : Camera3D
{
    public Vector3 Target { get; set; } = new(6f, 0f, 6f);
    public float Distance { get; set; } = 18f;
    public float YawRadians { get; set; } = Mathf.DegToRad(35f);
    public float PitchRadians { get; set; } = Mathf.DegToRad(48f);
    public bool Is2DMode { get; private set; }

    public event Action<Vector2>? ScreenTapped;

    private bool _rightButtonHeld;
    private bool _middleButtonHeld;
    private bool _isMouseCaptured;
    private Vector2 _capturedMousePos;

    private bool _leftPressed;
    private Vector2 _leftPressPos;

    // Estado Multi-Touch (Android / iOS)
    private readonly Dictionary<int, Vector2> _activeTouches = new();
    private Vector2 _singleTouchStartPos;
    private bool _singleTouchMoved;
    private float _previousPinchDistance;
    private float _mapCenterOffset;

    public override void _Ready()
    {
        Current = true;
        Near = 0.1f;
        Far = 1000f;
        UpdateCameraTransform();
    }

    public override void _Notification(int what)
    {
        // Garante que Alt+Tab ou saída de foco nunca deixem o cursor preso
        if (what == MainLoop.NotificationApplicationFocusOut)
            ForceReleaseAllMouseDrags();
    }

    public override void _Process(double delta)
    {
        // Sincronização defensiva caso o SO tenha perdido o evento de soltura
        if (_rightButtonHeld && !Input.IsMouseButtonPressed(MouseButton.Right))
            _rightButtonHeld = false;
        if (_middleButtonHeld && !Input.IsMouseButtonPressed(MouseButton.Middle))
            _middleButtonHeld = false;

        if (_isMouseCaptured && !_rightButtonHeld && !_middleButtonHeld)
            ReleaseMouseCapture();

        var focused = GetViewport()?.GuiGetFocusOwner();
        if (focused is LineEdit or TextEdit)
            return;

        if (Input.IsKeyPressed(Key.Ctrl))
            return;

        float forwardInput = (Input.IsKeyPressed(Key.W) ? 1f : 0f) - (Input.IsKeyPressed(Key.S) ? 1f : 0f);
        float rightInput   = (Input.IsKeyPressed(Key.D) ? 1f : 0f) - (Input.IsKeyPressed(Key.A) ? 1f : 0f);
        float upInput      = !Is2DMode ? ((Input.IsKeyPressed(Key.E) ? 1f : 0f) - (Input.IsKeyPressed(Key.Q) ? 1f : 0f)) : 0f;

        if (Mathf.IsZeroApprox(forwardInput) && Mathf.IsZeroApprox(rightInput) && Mathf.IsZeroApprox(upInput))
            return;

        Vector3 forwardXZ;
        Vector3 rightXZ;

        if (Is2DMode)
        {
            forwardXZ = Vector3.Forward;
            rightXZ = Vector3.Right;
        }
        else
        {
            forwardXZ = new Vector3(-GlobalTransform.Basis.Z.X, 0f, -GlobalTransform.Basis.Z.Z);
            forwardXZ = forwardXZ.LengthSquared() > 1e-5f ? forwardXZ.Normalized() : Vector3.Forward;

            rightXZ = new Vector3(GlobalTransform.Basis.X.X, 0f, GlobalTransform.Basis.X.Z);
            rightXZ = rightXZ.LengthSquared() > 1e-5f ? rightXZ.Normalized() : Vector3.Right;
        }

        var moveDir = (forwardXZ * forwardInput + rightXZ * rightInput + Vector3.Up * upInput).Normalized();
        float speed = Mathf.Max(6f, Distance * 0.85f);
        if (!_rightButtonHeld && Input.IsKeyPressed(Key.Shift))
            speed *= 2.5f;

        Target += moveDir * (speed * (float)delta);
        UpdateCameraTransform();
    }

    public void FocusOn(Vector3 center, float radius)
    {
        Target = center;
        Distance = Mathf.Max(4f, radius * 2.2f);
        UpdateCameraTransform();
    }

    public void Set2DMode(bool enable2D)
    {
        Is2DMode = enable2D;
        Projection = enable2D ? ProjectionType.Orthogonal : ProjectionType.Perspective;
        UpdateCameraTransform();
    }

    public void SetMapCenterOffset(float pixels)
    {
        _mapCenterOffset = pixels;
        UpdateCameraTransform();
    }

    /// <summary>
    /// Processa solturas e movimento capturado globalmente:
    /// evita que o cursor trave na borda do monitor ou seja interrompido ao passar sobre o HUD.
    /// </summary>
    public override void _Input(InputEvent @event)
    {
        if (@event is InputEventKey key && key.Pressed && key.Keycode == Key.Escape && _isMouseCaptured)
        {
            ForceReleaseAllMouseDrags();
            GetViewport().SetInputAsHandled();
            return;
        }

        if (@event is InputEventMouseButton mb && !mb.Pressed)
        {
            if (mb.ButtonIndex == MouseButton.Right)
            {
                _rightButtonHeld = false;
                if (!_middleButtonHeld) ReleaseMouseCapture();
            }
            else if (mb.ButtonIndex == MouseButton.Middle)
            {
                _middleButtonHeld = false;
                if (!_rightButtonHeld) ReleaseMouseCapture();
            }
            return;
        }

        if (_isMouseCaptured && @event is InputEventMouseMotion mm)
        {
            ApplyCapturedMouseMotion(mm);
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton mb:
                HandleMouseButton(mb);
                break;
            case InputEventMouseMotion mm when !_isMouseCaptured:
                if (_rightButtonHeld || _middleButtonHeld)
                    ApplyCapturedMouseMotion(mm);
                break;
            case InputEventScreenTouch st:
                HandleScreenTouch(st);
                break;
            case InputEventScreenDrag sd:
                HandleScreenDrag(sd);
                break;
            case InputEventMagnifyGesture mg:
                Distance = Mathf.Max(0.5f, Distance / Mathf.Max(0.2f, mg.Factor));
                UpdateCameraTransform();
                break;
        }
    }

    private void HandleMouseButton(InputEventMouseButton mb)
    {
        if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
        {
            Distance = Mathf.Max(0.5f, Distance * 0.88f);
            UpdateCameraTransform();
            return;
        }

        if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
        {
            Distance = Mathf.Max(0.5f, Distance * 1.14f);
            UpdateCameraTransform();
            return;
        }

        if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
        {
            _rightButtonHeld = true;
            BeginMouseCapture(mb.Position);
        }
        else if (mb.ButtonIndex == MouseButton.Middle && mb.Pressed)
        {
            _middleButtonHeld = true;
            BeginMouseCapture(mb.Position);
        }
        else if (mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _leftPressed = true;
                _leftPressPos = mb.Position;
            }
            else if (_leftPressed)
            {
                _leftPressed = false;
                if (mb.Position.DistanceTo(_leftPressPos) < 10f)
                    ScreenTapped?.Invoke(mb.Position);
            }
        }
    }

    private void BeginMouseCapture(Vector2 pressPos)
    {
        if (_isMouseCaptured) return;
        _capturedMousePos = pressPos;
        _isMouseCaptured = true;
        Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    private void ReleaseMouseCapture()
    {
        if (!_isMouseCaptured) return;
        _isMouseCaptured = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        GetViewport()?.WarpMouse(_capturedMousePos);
    }

    private void ForceReleaseAllMouseDrags()
    {
        _rightButtonHeld = false;
        _middleButtonHeld = false;
        ReleaseMouseCapture();
    }

    private void ApplyCapturedMouseMotion(InputEventMouseMotion mm)
    {
        bool shiftHeld = mm.ShiftPressed || Input.IsKeyPressed(Key.Shift);
        bool shouldPan = _middleButtonHeld || (_rightButtonHeld && (Is2DMode || shiftHeld));

        if (shouldPan)
        {
            PanByScreenDelta(mm.Relative);
            UpdateCameraTransform();
        }
        else if (_rightButtonHeld && !Is2DMode)
        {
            YawRadians -= mm.Relative.X * 0.0065f;
            PitchRadians = Mathf.Clamp(PitchRadians + mm.Relative.Y * 0.0065f, Mathf.DegToRad(5f), Mathf.DegToRad(89f));
            UpdateCameraTransform();
        }
    }

    private void HandleScreenTouch(InputEventScreenTouch st)
    {
        if (st.Pressed)
        {
            _activeTouches[st.Index] = st.Position;
            if (_activeTouches.Count == 1)
            {
                _singleTouchStartPos = st.Position;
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
            if (_activeTouches.Count == 1 && !_singleTouchMoved && st.Position.DistanceTo(_singleTouchStartPos) < 18f)
                ScreenTapped?.Invoke(st.Position);

            _activeTouches.Remove(st.Index);
            if (_activeTouches.Count < 2)
                _previousPinchDistance = 0f;
        }
    }

    private void HandleScreenDrag(InputEventScreenDrag sd)
    {
        _activeTouches[sd.Index] = sd.Position;

        if (_activeTouches.Count == 1)
        {
            if (sd.Position.DistanceTo(_singleTouchStartPos) > 12f)
                _singleTouchMoved = true;

            if (Is2DMode)
                PanByScreenDelta(sd.Relative);
            else
            {
                YawRadians -= sd.Relative.X * 0.007f;
                PitchRadians = Mathf.Clamp(PitchRadians + sd.Relative.Y * 0.007f, Mathf.DegToRad(5f), Mathf.DegToRad(89f));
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
        Vector3 right = Is2DMode ? Vector3.Right : GlobalTransform.Basis.X;
        Vector3 forwardXZ;

        if (Is2DMode)
        {
            forwardXZ = Vector3.Forward;
        }
        else
        {
            forwardXZ = new Vector3(-GlobalTransform.Basis.Z.X, 0f, -GlobalTransform.Basis.Z.Z);
            forwardXZ = forwardXZ.LengthSquared() > 1e-5f ? forwardXZ.Normalized() : Vector3.Forward;
        }

        Target -= right * (delta.X * panSpeed);
        Target += forwardXZ * (delta.Y * panSpeed);
    }

    public void UpdateCameraTransform()
    {
        Far = Mathf.Max(600f, Distance * 8f);
        float viewportHeight = Mathf.Max(1f, GetViewport().GetVisibleRect().Size.Y);

        // Converte o recuo lateral em unidades do mundo no plano que contém o alvo.
        if (Is2DMode)
        {
            Size = Mathf.Max(1.5f, Distance * 1.1f);
            HOffset = -_mapCenterOffset * Size / viewportHeight;
            float camHeight = Mathf.Max(80f, Distance * 1.5f);
            LookAtFromPosition(Target + new Vector3(0f, camHeight, 0.001f), Target, Vector3.Forward);
            return;
        }

        float cosPitch = Mathf.Cos(PitchRadians);
        float visibleHeight = 2f * Distance * Mathf.Tan(Mathf.DegToRad(Fov) * 0.5f);
        HOffset = -_mapCenterOffset * visibleHeight / viewportHeight;
        var offset = new Vector3(
            Distance * cosPitch * Mathf.Sin(YawRadians),
            Distance * Mathf.Sin(PitchRadians),
            Distance * cosPitch * Mathf.Cos(YawRadians));

        LookAtFromPosition(Target + offset, Target, Vector3.Up);
    }
}
