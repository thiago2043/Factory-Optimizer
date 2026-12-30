using System.Text;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Godot.Viewport;
using Godot;

namespace FactoryOptimizer.Godot.UI;

/// <summary>
/// Painel do guia de montagem em blocos (com progresso persistível, BOM por bloco/total
/// e destaque rápido por item/linha no mapa 3D).
/// </summary>
public sealed partial class BuildGuidePanel : VBoxContainer
{
    private FoldableContainer _guideContainer = null!;
    private CheckBox _activeCheck = null!;
    private ProgressBar _progressBar = null!;
    private Label _progressLabel = null!;
    private OptionButton _stepOption = null!;
    private Button _prevBtn = null!;
    private Button _focusBtn = null!;
    private Button _nextBtn = null!;
    private Button _nextOrderBtn = null!;
    private RichTextLabel _stepDetails = null!;
    private CheckBox _autoFocusCheck = null!;
    private CheckBox _ghostFutureCheck = null!;
    private CheckBox _xrayCurrentCheck = null!;
    private Button _resetBtn = null!;

    private OptionButton _highlightItemOption = null!;
    private FoldableContainer _totalBomContainer = null!;
    private RichTextLabel _totalBomText = null!;
    private Button _copyBomBtn = null!;

    private BuildGuidePlan? _plan;
    private int _currentStepIndex;
    private bool _isActive;
    private bool _suppressSignals;
    private string? _highlightItemId;
    private Dictionary<BuildGuidePieceKey, int> _stepByPiece = [];
    private ILookup<int, BuildGuideOrderHint>? _ordersByStep;
    private readonly List<BuildGuideTransportPiece> _orderLinks = [];
    private BuildGuideTransportPiece? _focusedOrderPiece;

    public event Action? VisualStateChanged;
    public event Action<BoundingBox3D>? FocusBoundsRequested;
    public event Action<string, int, bool>? ProgressChanged;

    public string? HighlightItemId => _highlightItemId;

    public BoundingBox3D? CurrentStepBounds =>
        _isActive && _plan is { Steps.Count: > 0 } && _currentStepIndex >= 0 && _currentStepIndex < _plan.Steps.Count
            ? _plan.Steps[_currentStepIndex].Bounds
            : null;

    public BuildGuideRenderState? CurrentRenderState
    {
        get
        {
            if (!_isActive || _plan is null || _plan.Steps.Count == 0)
                return null;

            var builtEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var currentEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var builtPieces = new HashSet<BuildGuidePieceKey>();
            var currentPieces = new HashSet<BuildGuidePieceKey>();

            for (int i = 0; i < _plan.Steps.Count; i++)
            {
                var step = _plan.Steps[i];
                if (i < _currentStepIndex)
                {
                    foreach (var id in step.EntityIds) builtEntities.Add(id);
                    foreach (var p in step.TransportPieces) builtPieces.Add(p.Key);
                }
                else if (i == _currentStepIndex)
                {
                    foreach (var id in step.EntityIds) currentEntities.Add(id);
                    foreach (var p in step.TransportPieces) currentPieces.Add(p.Key);
                }
            }

            // Inspecionar uma peça de outro bloco não avança o progresso do guia.
            if (_focusedOrderPiece is { } focused)
            {
                currentEntities.Clear();
                currentPieces.Clear();
                currentPieces.Add(focused.Key);
            }

            return new BuildGuideRenderState(
                IsActive: true,
                ShowFutureAsGhost: _ghostFutureCheck.ButtonPressed,
                BuiltEntityIds: builtEntities,
                CurrentEntityIds: currentEntities,
                BuiltTransportPieces: builtPieces,
                CurrentTransportPieces: currentPieces,
                ShowCurrentThroughWalls: _xrayCurrentCheck.ButtonPressed);
        }
    }

    public BuildGuidePanel()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 6);
        BuildUi();
    }

    private void BuildUi()
    {
        _guideContainer = new FoldableContainer
        {
            Title = "Guia de montagem em blocos",
            Folded = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        AddChild(_guideContainer);

        var guideBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        guideBox.AddThemeConstantOverride("separation", 6);
        _guideContainer.AddChild(guideBox);

        _activeCheck = new CheckBox
        {
            Text = "Ativar guia passo a passo",
            TooltipText = "Mostra um bloco construtivo por vez: já montados esmaecidos, bloco atual em destaque e próximos ocultos (ou fantasmas)."
        };
        _activeCheck.Toggled += on =>
        {
            if (_suppressSignals) return;
            _isActive = on && _plan is { Steps.Count: > 0 };
            RefreshUiState(emitFocus: _isActive && _autoFocusCheck.ButtonPressed);
            EmitProgress();
            VisualStateChanged?.Invoke();
        };
        guideBox.AddChild(_activeCheck);

        _progressBar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 100,
            Value = 0,
            CustomMinimumSize = new Vector2(0, 18),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        guideBox.AddChild(_progressBar);

        _progressLabel = new Label
        {
            Text = "Sem layout carregado.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _progressLabel.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        guideBox.AddChild(_progressLabel);

        _stepOption = new OptionButton
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            FitToLongestItem = false,
            CustomMinimumSize = new Vector2(0, 38),
            TooltipText = "Pula diretamente para qualquer bloco da montagem."
        };
        _stepOption.ItemSelected += idx =>
        {
            if (_suppressSignals || _plan is null || _plan.Steps.Count == 0) return;
            _currentStepIndex = Math.Clamp((int)idx, 0, _plan.Steps.Count - 1);
            RefreshUiState(emitFocus: _isActive && _autoFocusCheck.ButtonPressed);
            EmitProgress();
            VisualStateChanged?.Invoke();
        };
        guideBox.AddChild(_stepOption);

        var navRow = new GridContainer { Columns = 3, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        navRow.AddThemeConstantOverride("h_separation", 4);
        _prevBtn = MakeBtn("◀ Anterior", () => StepDelta(-1), "Volta para o bloco anterior (atalho: [).");
        _focusBtn = MakeBtn("Focar bloco", FocusCurrentStep, "Centraliza a câmera no bloco atual (atalho: F).");
        _nextBtn = MakeBtn("Próximo ▶", () => StepDelta(1), "Avança para o próximo bloco (atalho: ]).");
        navRow.AddChild(_prevBtn);
        navRow.AddChild(_focusBtn);
        navRow.AddChild(_nextBtn);
        guideBox.AddChild(navRow);

        _nextOrderBtn = MakeBtn("Próxima ordem importante", FocusNextOrderStep,
            "Pula para o próximo bloco que contém uma saída sensível à ordem de montagem.");
        _nextOrderBtn.Visible = false;
        guideBox.AddChild(_nextOrderBtn);

        _stepDetails = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = true,
            ScrollActive = false,
            SelectionEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Text = "Gere ou abra uma fábrica para liberar os blocos de montagem."
        };
        _stepDetails.MetaClicked += FocusOrderPiece;
        guideBox.AddChild(_stepDetails);

        var optsRow = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        optsRow.AddThemeConstantOverride("h_separation", 8);
        optsRow.AddThemeConstantOverride("v_separation", 4);
        _autoFocusCheck = new CheckBox
        {
            Text = "Foco auto",
            ButtonPressed = true,
            TooltipText = "Move suavemente a câmera para enquadrar o bloco ao trocar de passo."
        };
        _ghostFutureCheck = new CheckBox
        {
            Text = "Futuros fantasma",
            ButtonPressed = false,
            TooltipText = "Mostra peças ainda não montadas de forma translúcida em vez de ocultá-las."
        };
        _ghostFutureCheck.Toggled += _ =>
        {
            if (_suppressSignals) return;
            VisualStateChanged?.Invoke();
        };
        _xrayCurrentCheck = new CheckBox
        {
            Text = "Raio-X do passo",
            ButtonPressed = true,
            TooltipText = "Destaca as peças do passo atual através de máquinas já montadas."
        };
        _xrayCurrentCheck.Toggled += _ =>
        {
            if (_suppressSignals) return;
            VisualStateChanged?.Invoke();
        };
        _resetBtn = MakeBtn("Reiniciar", () =>
        {
            if (_plan is null || _plan.Steps.Count == 0) return;
            _currentStepIndex = 0;
            RefreshUiState(emitFocus: _isActive && _autoFocusCheck.ButtonPressed);
            EmitProgress();
            VisualStateChanged?.Invoke();
        }, "Volta ao primeiro passo da montagem.");
        _resetBtn.CustomMinimumSize = new Vector2(82, 32);
        optsRow.AddChild(_autoFocusCheck);
        optsRow.AddChild(_ghostFutureCheck);
        optsRow.AddChild(_xrayCurrentCheck);
        optsRow.AddChild(_resetBtn);
        guideBox.AddChild(optsRow);

        var highlightRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        highlightRow.AddThemeConstantOverride("separation", 6);
        var hLabel = new Label { Text = "Destacar linha:" };
        hLabel.AddThemeColorOverride("font_color", FactoryHudTheme.Muted);
        _highlightItemOption = new OptionButton
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            FitToLongestItem = false,
            CustomMinimumSize = new Vector2(0, 36),
            TooltipText = "Destaca apenas as máquinas e linhas de transporte que manipulam o item selecionado."
        };
        _highlightItemOption.ItemSelected += idx =>
        {
            if (_suppressSignals) return;
            _highlightItemId = idx <= 0 ? null : _highlightItemOption.GetItemMetadata((int)idx).AsString();
            VisualStateChanged?.Invoke();
        };
        highlightRow.AddChild(hLabel);
        highlightRow.AddChild(_highlightItemOption);
        AddChild(highlightRow);

        _totalBomContainer = new FoldableContainer
        {
            Title = "Lista de materiais (BOM total)",
            Folded = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        AddChild(_totalBomContainer);

        var bomBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        bomBox.AddThemeConstantOverride("separation", 4);
        _totalBomContainer.AddChild(bomBox);

        _totalBomText = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = true,
            ScrollActive = false,
            SelectionEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Text = "Sem layout carregado."
        };
        bomBox.AddChild(_totalBomText);

        _copyBomBtn = MakeBtn("Copiar BOM", CopyBomToClipboard, "Copia a lista completa de materiais para a área de transferência.");
        _copyBomBtn.CustomMinimumSize = new Vector2(0, 34);
        bomBox.AddChild(_copyBomBtn);
    }

    public void SyncLayout(
        FactoryLayout? layout,
        FactoryCatalog catalog,
        (string Signature, int StepIndex, bool Active)? savedProgress = null)
    {
        _suppressSignals = true;
        try
        {
            if (layout is null || (layout.Placeables.Count == 0 && layout.Routes.Count == 0 && layout.Space.FixedAnchors.Count == 0))
            {
                _plan = null;
                _currentStepIndex = 0;
                _isActive = false;
                _highlightItemId = null;
                _stepByPiece.Clear();
                _ordersByStep = null;
                _stepOption.Clear();
                _highlightItemOption.Clear();
                _highlightItemOption.AddItem("(Todos)");
                _highlightItemOption.SetItemMetadata(0, "");
                _totalBomText.Text = "Sem layout carregado.";
                _copyBomBtn.Disabled = true;
                RefreshUiState(emitFocus: false);
                return;
            }

            var newPlan = BuildGuidePlanner.Create(layout, catalog);
            bool sameLayout = _plan is not null && _plan.LayoutSignature == newPlan.LayoutSignature;
            _plan = newPlan;

            if (!sameLayout)
            {
                if (savedProgress is { } sp && sp.Signature == newPlan.LayoutSignature && newPlan.Steps.Count > 0)
                {
                    _currentStepIndex = Math.Clamp(sp.StepIndex, 0, newPlan.Steps.Count - 1);
                    _isActive = sp.Active;
                }
                else
                {
                    _currentStepIndex = 0;
                    _isActive = false;
                }
            }
            else if (newPlan.Steps.Count > 0)
            {
                _currentStepIndex = Math.Clamp(_currentStepIndex, 0, newPlan.Steps.Count - 1);
            }

            _stepByPiece = newPlan.Steps
                .SelectMany(step => step.TransportPieces.Select(piece => (piece.Key, step.Index)))
                .ToDictionary(entry => entry.Key, entry => entry.Index);
            _ordersByStep = newPlan.OrderHints.SelectMany(hint =>
                    new[] { _stepByPiece[hint.Source.Key], _stepByPiece[hint.SameLevelReceiver.Key],
                        _stepByPiece[hint.LowerReceiver.Key] }
                    .Distinct().Select(index => (Index: index, Hint: hint)))
                .ToLookup(entry => entry.Index, entry => entry.Hint);

            _stepOption.Clear();
            foreach (var step in newPlan.Steps)
            {
                string orderLabel = _ordersByStep.Contains(step.Index) ? "Ordem importante · " : "";
                _stepOption.AddItem($"{step.Index}. {orderLabel}{step.Title}");
            }

            PopulateHighlightItems(layout, catalog);
            PopulateTotalBom(newPlan);
            RefreshUiState(emitFocus: false);
        }
        finally
        {
            _suppressSignals = false;
        }
    }

    public bool StepDelta(int delta)
    {
        if (!_isActive || _plan is null || _plan.Steps.Count == 0)
            return false;

        int next = Math.Clamp(_currentStepIndex + delta, 0, _plan.Steps.Count - 1);
        if (next == _currentStepIndex) return true;
        _currentStepIndex = next;
        RefreshUiState(emitFocus: _autoFocusCheck.ButtonPressed);
        EmitProgress();
        VisualStateChanged?.Invoke();
        return true;
    }

    public (string Signature, int StepIndex, bool Active)? GetProgressToPersist()
    {
        if (_plan is null || _plan.Steps.Count == 0) return null;
        return (_plan.LayoutSignature, _currentStepIndex, _isActive);
    }

    private void FocusCurrentStep()
    {
        if (CurrentStepBounds is not { } bounds) return;
        if (_focusedOrderPiece is not null)
        {
            _focusedOrderPiece = null;
            VisualStateChanged?.Invoke();
        }
        FocusBoundsRequested?.Invoke(bounds);
    }

    private void FocusNextOrderStep()
    {
        if (!_isActive || _plan is not { OrderHints.Count: > 0 } plan) return;
        var indices = plan.OrderHints.Select(hint => _stepByPiece[hint.Source.Key] - 1).Distinct().Order().ToArray();
        _currentStepIndex = indices.FirstOrDefault(index => index > _currentStepIndex, indices[0]);
        RefreshUiState(emitFocus: true);
        EmitProgress();
        VisualStateChanged?.Invoke();
    }

    private void FocusOrderPiece(Variant meta)
    {
        if (!_isActive || !int.TryParse(meta.AsString(), out int index) || index < 0 || index >= _orderLinks.Count)
            return;
        _focusedOrderPiece = _orderLinks[index];
        VisualStateChanged?.Invoke();
        FocusBoundsRequested?.Invoke(_focusedOrderPiece.Bounds);
    }

    private void EmitProgress()
    {
        if (_plan is null) return;
        ProgressChanged?.Invoke(_plan.LayoutSignature, _currentStepIndex, _isActive);
    }

    private void PopulateHighlightItems(FactoryLayout layout, FactoryCatalog catalog)
    {
        var items = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in layout.Routes.Values)
            if (!string.IsNullOrWhiteSpace(route.ItemId)) items.Add(route.ItemId);

        foreach (var m in layout.Placeables.Values.OfType<MachineInstance>())
        {
            foreach (string recipeId in m.AssignedRecipeIds)
            {
                if (!catalog.Recipes.TryGetValue(recipeId, out var rec)) continue;
                foreach (var k in rec.Inputs.Keys) items.Add(k);
                foreach (var k in rec.Outputs.Keys) items.Add(k);
            }
        }

        string? prev = _highlightItemId;
        _highlightItemOption.Clear();
        _highlightItemOption.AddItem("(Todos)");
        _highlightItemOption.SetItemMetadata(0, "");
        int selected = 0;
        foreach (var id in items)
        {
            int idx = _highlightItemOption.ItemCount;
            string name = catalog.Items.GetValueOrDefault(id)?.DisplayName ?? id;
            _highlightItemOption.AddItem(name);
            _highlightItemOption.SetItemMetadata(idx, id);
            if (prev is not null && string.Equals(prev, id, StringComparison.OrdinalIgnoreCase))
                selected = idx;
        }
        _highlightItemOption.Select(selected);
        _highlightItemId = selected == 0 ? null : _highlightItemOption.GetItemMetadata(selected).AsString();
    }

    private void PopulateTotalBom(BuildGuidePlan plan)
    {
        if (plan.TotalBom.Count == 0)
        {
            _totalBomText.Text = "Nenhuma peça no layout.";
            _copyBomBtn.Disabled = true;
            return;
        }

        var sb = new StringBuilder();
        string? currentKind = null;
        foreach (var entry in plan.TotalBom)
        {
            if (entry.Kind != currentKind)
            {
                currentKind = entry.Kind;
                sb.AppendLine($"[b][color=#8ad9dd]{currentKind}[/color][/b]");
            }
            sb.AppendLine($"  • {entry.Quantity}× {entry.DisplayName}");
        }
        _totalBomText.Text = sb.ToString().TrimEnd();
        _copyBomBtn.Disabled = false;
    }

    private void RefreshUiState(bool emitFocus)
    {
        _focusedOrderPiece = null;
        _orderLinks.Clear();
        bool hasPlan = _plan is { Steps.Count: > 0 };
        _activeCheck.Disabled = !hasPlan;
        _activeCheck.SetPressedNoSignal(_isActive && hasPlan);
        _stepOption.Disabled = !hasPlan || !_isActive;
        _prevBtn.Disabled = !hasPlan || !_isActive || _currentStepIndex <= 0;
        _nextBtn.Disabled = !hasPlan || !_isActive || _currentStepIndex >= (_plan?.Steps.Count ?? 1) - 1;
        _focusBtn.Disabled = !hasPlan || !_isActive;
        _resetBtn.Disabled = !hasPlan || !_isActive || _currentStepIndex == 0;
        _nextOrderBtn.Visible = _plan is { OrderHints.Count: > 0 };
        _nextOrderBtn.Disabled = !_isActive;

        if (!hasPlan)
        {
            _guideContainer.Title = "Guia de montagem em blocos";
            _progressBar.Value = 0;
            _progressLabel.Text = "Sem layout carregado.";
            _stepDetails.Text = "Gere ou abra uma fábrica para liberar os blocos de montagem.";
            return;
        }

        var plan = _plan!;
        var step = plan.Steps[_currentStepIndex];
        int builtPieces = plan.Steps.Take(_currentStepIndex).Sum(s => s.EntityIds.Count + s.TransportPieces.Count);
        int currentPieces = step.EntityIds.Count + step.TransportPieces.Count;
        int pct = (int)Math.Round(100.0 * (_currentStepIndex + 1) / plan.Steps.Count);

        _guideContainer.Title = _isActive
            ? $"Guia de montagem (Passo {_currentStepIndex + 1}/{plan.Steps.Count})"
            : $"Guia de montagem em blocos ({plan.Steps.Count})";

        _progressBar.Value = _isActive ? pct : 0;
        _progressLabel.Text = $"Passo {_currentStepIndex + 1} / {plan.Steps.Count} ({pct}%) · {builtPieces + currentPieces}/{plan.TotalPieceCount} peças";
        _stepOption.Select(_currentStepIndex);

        string complexityLabel = step.ComplexityScore <= 3.5
            ? "[color=#4ade80]Simples[/color]"
            : step.ComplexityScore <= 6.0
                ? "[color=#facc15]Moderado[/color]"
                : "[color=#fb923c]Detalhado[/color]";

        var sb = new StringBuilder();
        sb.AppendLine($"[b]{step.Title}[/b]");
        sb.AppendLine($"Categoria: {step.Category} · Andar Y={step.MinY}{(step.MaxY > step.MinY ? $"..{step.MaxY}" : "")} · {complexityLabel}");
        sb.AppendLine($"Posição: [b]{step.PlacementHint}[/b]");
        if (step.Bom.Count > 0)
            sb.AppendLine("Pegar neste bloco: " + string.Join(", ", step.Bom.Select(b => $"[b]{b.Quantity}×[/b] {b.DisplayName}")));
        AppendOrderHints(sb, step.Index);
        _stepDetails.Text = sb.ToString().TrimEnd();

        if (emitFocus)
            FocusBoundsRequested?.Invoke(step.Bounds);
    }

    private void AppendOrderHints(StringBuilder text, int stepIndex)
    {
        if (_ordersByStep is null || !_ordersByStep.Contains(stepIndex)) return;
        text.AppendLine();
        text.AppendLine("[b][color=#facc15]Ordem importante[/color][/b]");
        text.AppendLine("Siga a ordem indicada para essas peças, mesmo quando estiverem em blocos diferentes. Confira a ligação antes de liberar itens.");
        if (_isActive)
            text.AppendLine("Toque ou clique no nome da peça para localizá-la no mapa.");
        foreach (var hint in _ordersByStep[stepIndex])
        {
            text.AppendLine();
            text.AppendLine($"Saída {hint.ExitCell} de {OrderPieceLink(hint.Source)}");
            if (hint.FirstReceiver is { } first && hint.LaterReceiver is { } later)
            {
                text.AppendLine($"[b]1. Monte primeiro[/b] {OrderPieceLink(first)}");
                text.AppendLine($"[b]2. Monte depois[/b] {OrderPieceLink(later)}");
            }
            else
            {
                text.AppendLine("O layout não indica uma sequência compatível para este ponto. Confira a ligação entre os receptores abaixo.");
                text.AppendLine($"• {OrderPieceLink(hint.SameLevelReceiver)}");
                text.AppendLine($"• {OrderPieceLink(hint.LowerReceiver)}");
            }
        }
    }

    private string OrderPieceLink(BuildGuideTransportPiece piece)
    {
        var heading = piece.Key.Heading switch
        {
            Direction3D.North => "Norte",
            Direction3D.East => "Leste",
            Direction3D.South => "Sul",
            Direction3D.West => "Oeste",
            Direction3D.Up => "Cima",
            _ => "Baixo"
        };
        string name = piece.DisplayName.Replace("[", "[lb]");
        string label = $"{name} · {piece.Key.Origin} · {heading} (bloco {_stepByPiece[piece.Key]})";
        if (!_isActive) return label;
        int link = _orderLinks.Count;
        _orderLinks.Add(piece);
        return $"[url={link}]{label}[/url]";
    }

    private void CopyBomToClipboard()
    {
        if (_plan is null || _plan.TotalBom.Count == 0) return;
        var text = string.Join("\n", _plan.TotalBom.Select(b => $"[{b.Kind}] {b.Quantity}x {b.DisplayName}"));
        DisplayServer.ClipboardSet(text);
    }

    private static Button MakeBtn(string text, Action onClick, string tooltip)
    {
        var btn = new Button
        {
            Text = text,
            TooltipText = tooltip,
            CustomMinimumSize = new Vector2(0, 36),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true
        };
        btn.Pressed += onClick;
        return btn;
    }
}
