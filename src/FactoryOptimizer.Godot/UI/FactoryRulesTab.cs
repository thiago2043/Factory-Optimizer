using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using Godot;

namespace FactoryOptimizer.Godot.UI;

internal sealed class FactoryRulesTab(FactorySession session, Action<string> showStatus)
{
    private static readonly string[] EffectLabels =
    [
        "Bloquear transferência", "Proibir posicionamento", "Desativar receita",
        "Inverter prioridade das saídas", "Exigir entrada encostada na saída",
        "Preferir saída à esquerda", "Preferir saída à direita", "Exigir entrada de esteira", "Definir visão de queda",
        "Exigir continuação reta na retirada lateral",
        "Ignorar prioridade global de saídas"
    ];

    internal static string EffectLabel(FactoryRuleEffect effect) => EffectLabels[(int)effect];

    private ItemList _list = null!;
    private OptionButton _effect = null!;
    private OptionButton _condition = null!;
    private LineEdit _subject = null!;
    private LineEdit _offset = null!;
    private LineEdit _neighbor = null!;
    private LineEdit _dropReceiver = null!;
    private FormNumber _dropHeight = null!;
    private readonly Dictionary<Direction3D, CheckBox> _headings = new();
    private IReadOnlyList<FactoryRule> _shownRules = Array.Empty<FactoryRule>();
    private FactoryCatalog? _shownCatalog;
    private Action? _syncCondition;

    public Control BuildTab()
    {
        var (scroll, box) = CatalogEditorTabs.CreateScrollTab("FactoryRules");
        _list = new ItemList { CustomMinimumSize = new Vector2(0, 105),
            TooltipText = "Salvar aplica os campos alterados às regras selecionadas." };
        CatalogEditorTabs.BindStandardSelection(_list, LoadSelection);
        box.AddChild(_list);

        AddLabel("Ação");
        _effect = MakeOption(EffectLabels);
        _effect.TooltipText = "Escolha o efeito aplicado quando o alvo e a condição correspondem.";
        CatalogEditorTabs.DescribeOptions(_effect,
            "Impede a transferência de itens pela peça quando a condição se aplica.",
            "Torna inválida a posição da peça quando a condição se aplica.",
            "Exclui as receitas correspondentes das opções consideradas pelo planejador.",
            "Lê a lista de prioridade das saídas na ordem inversa para as direções escolhidas.",
            "Exige que a saída esteja encostada em uma entrada física compatível.",
            "Prioriza a saída do lado esquerdo de quem olha no sentido do fluxo.",
            "Prioriza a saída do lado direito de quem olha no sentido do fluxo.",
            "Limita os destinos às faces marcadas como entradas de esteira.",
            "Define a altura máxima de queda para um remetente e receptor. A última regra correspondente prevalece.",
            "Exige continuação em linha reta à frente na esteira (ou rampa descendente) quando esta peça faz retirada lateral.",
            "Mantém a ordem local exata das saídas declaradas na peça, ignorando regras globais por direção no mapa.");
        box.AddChild(_effect);
        AddLabel("Elemento-alvo");
        _subject = new LineEdit { PlaceholderText = "ID do alvo, @tag (ex: @miner) ou * para todos",
            TooltipText = "Alvo da regra. Use um ID, uma tag ou * para abranger todos os alvos compatíveis com a ação." };
        box.AddChild(_subject);
        AddLabel("Quando aplicar");
        _condition = MakeOption("Se o elemento estiver presente", "Se o elemento estiver ausente", "Sempre", "Na grade 2D", "Na grade 3D");
        _condition.TooltipText = "Escolha quando a regra entra em vigor.";
        CatalogEditorTabs.DescribeOptions(_condition,
            "Aplica a regra se houver um elemento correspondente na posição relativa informada.",
            "Aplica a regra se a posição relativa estiver sem o elemento indicado.",
            "Aplica a regra nos ambientes em que a ação é compatível.",
            "Aplica a regra somente em projetos de grade plana.",
            "Aplica a regra somente em projetos com altura.");
        box.AddChild(_condition);
        var positionFields = new VBoxContainer();
        positionFields.AddChild(new Label { Text = "Posição relativa ao alvo (X,Y,Z)", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        _offset = new LineEdit { PlaceholderText = "Ex.: 0,0,-1", Text = "0,0,-1",
            TooltipText = "Deslocamento local X,Y,Z a partir da origem do alvo. A posição acompanha a rotação da peça." };
        positionFields.AddChild(_offset);
        _neighbor = new LineEdit { PlaceholderText = "ID do elemento, @tag ou * para qualquer um",
            TooltipText = "Elemento procurado na posição relativa usada pela condição." };
        positionFields.AddChild(_neighbor);
        box.AddChild(positionFields);
        var dropFields = new VBoxContainer();
        _dropReceiver = new LineEdit { Name = "DropRuleReceiver", PlaceholderText = "ID do receptor ou * para qualquer peça",
            TooltipText = "ID ou tag da peça que recebe a queda. Use * ou deixe vazio para qualquer receptor." };
        var dropHeight = new SpinBox { Name = "DropRuleHeight", MinValue = 0, MaxValue = int.MaxValue, Step = 1, Value = 1,
            Prefix = "Blocos ", TooltipText = "Desnível entre a saída e a entrada real que recebe a queda." };
        _dropHeight = new FormNumber(dropHeight);
        dropFields.AddChild(_dropReceiver);
        dropFields.AddChild(dropHeight);
        dropFields.AddChild(new Label { Text = "A última regra de visão de queda que corresponder à saída e ao receptor prevalece. Coloque as exceções abaixo da regra geral.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart });
        box.AddChild(dropFields);
        var headingFields = new VBoxContainer();
        var headingHint = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        headingFields.AddChild(headingHint);
        var headingGrid = new GridContainer { Columns = 2 };
        foreach (var (direction, title) in new[]
        {
            (Direction3D.North, "Norte"), (Direction3D.East, "Leste"),
            (Direction3D.South, "Sul"), (Direction3D.West, "Oeste")
        })
        {
            var check = new CheckBox { Text = title, CustomMinimumSize = new Vector2(0, 40),
                TooltipText = $"Inclui a direção {title.ToLowerInvariant()} no mapa. Sem marcações, a regra vale para todas as direções." };
            _headings.Add(direction, check);
            headingGrid.AddChild(check);
        }
        headingFields.AddChild(headingGrid);
        box.AddChild(headingFields);

        void SyncCondition()
        {
            var effect = (FactoryRuleEffect)_effect.Selected;
            bool production = effect == FactoryRuleEffect.DisableRecipe;
            bool canUseNeighbors = effect is FactoryRuleEffect.BlockTransfer or FactoryRuleEffect.ForbidPlacement;
            headingHint.Text = effect is FactoryRuleEffect.PreferLeftOutput or FactoryRuleEffect.PreferRightOutput
                ? "Direção da saída no mapa. Olhe no sentido do fluxo para identificar os lados. Sem seleção, vale para todas as direções. Saídas alternadas mantêm a alternância."
                : effect == FactoryRuleEffect.RequireBeltInput
                ? "Indique o ID da peça que envia. Só recebe quem tiver a face marcada com a ferramenta Esteira. A visão de queda da saída limita o desnível. Sem direção marcada, vale para todos os giros."
                : effect == FactoryRuleEffect.IgnoreGlobalOutputPriority
                ? "Impede que regras globais de esquerda/direita ou inversão alterem a ordem local das saídas do alvo."
                : "Direção no mapa (nenhuma marcada = todas)";
            _condition.SetItemDisabled(0, !canUseNeighbors);
            _condition.SetItemDisabled(1, !canUseNeighbors);
            if (!canUseNeighbors && _condition.Selected < 2) _condition.Select(2);
            positionFields.Visible = _condition.Selected < 2;
            dropFields.Visible = effect == FactoryRuleEffect.SetDropSightHeight;
            headingFields.Visible = !production;
        }
        _syncCondition = SyncCondition;
        _effect.ItemSelected += _ => SyncCondition();
        _condition.ItemSelected += _ => SyncCondition();
        SyncCondition();
        var actions = new GridContainer { Columns = 2 };
        AddButton(actions, "Salvar regra", SaveRule, "Atualiza a regra selecionada ou adiciona uma nova regra ao final.");
        AddButton(actions, "Nova regra", Clear, "Limpa a seleção para cadastrar uma regra separada.");
        AddButton(actions, "Excluir regra", Delete, "Remove do projeto a regra selecionada.");
        AddButton(actions, "Subir na lista", () => MoveRule(-1), "Move a regra para antes da anterior. Em ações com precedência, a última que corresponde vence.");
        AddButton(actions, "Descer na lista", () => MoveRule(1), "Move a regra para depois da próxima. Use para colocar uma exceção depois da regra geral.");
        box.AddChild(actions);
        FactorySnapshotOverlay.Attach(scroll, session, showStatus);
        return scroll;

        void AddLabel(string text) => box.AddChild(new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart });
    }

    public void Refresh()
    {
        var rules = session.Physics.FactoryRules ?? Array.Empty<FactoryRule>();
        bool sameProject = ReferenceEquals(_shownCatalog, session.Catalog);
        if (sameProject && _shownRules.SequenceEqual(rules)) return;
        var selected = sameProject && rules.Count == _shownRules.Count ? _list.GetSelectedItems() : [];
        _shownCatalog = session.Catalog;
        _shownRules = rules;
        _list.Clear();
        foreach (var rule in rules)
        {
            string directions = rule.Headings is { Count: > 0 }
                ? " · " + string.Join(", ", rule.Headings.Select(TransportEditorTab.FaceName)) : "";
            string detail = rule.Effect == FactoryRuleEffect.SetDropSightHeight
                ? $" · {rule.DropSightHeight} bloco(s) → {rule.NeighborId}" : "";
            _list.AddItem($"{rule.SubjectId} · {_effect.GetItemText((int)rule.Effect)}{detail}{directions}");
        }
        foreach (int index in selected) _list.Select(index, single: false);
        LoadSelection();
    }

    private void LoadSelection()
    {
        int index = _list.GetSelectedItems().FirstOrDefault(-1);
        if (index < 0) Clear();
        else LoadRule(index);
    }

    private void LoadRule(int index)
    {
        var rule = session.Physics.FactoryRules![index];
        _effect.Select((int)rule.Effect);
        _condition.Select(rule.Condition == FactoryRuleCondition.RelativeElement ? (rule.WhenPresent ? 0 : 1) : (int)rule.Condition + 1);
        _subject.Text = rule.SubjectId;
        _offset.Text = $"{rule.RelativeCell.X},{rule.RelativeCell.Y},{rule.RelativeCell.Z}";
        _neighbor.Text = rule.NeighborId;
        _dropReceiver.Text = rule.Effect == FactoryRuleEffect.SetDropSightHeight ? rule.NeighborId : "";
        _dropHeight.Load(rule.DropSightHeight ?? 1);
        foreach (var (direction, check) in _headings)
            check.ButtonPressed = rule.Headings?.Contains(direction) == true;
        _syncCondition?.Invoke();
    }

    private void SaveRule()
    {
        var condition = _condition.Selected < 2 ? FactoryRuleCondition.RelativeElement : (FactoryRuleCondition)(_condition.Selected - 1);
        var offset = GridCoord3D.Zero;
        if (string.IsNullOrWhiteSpace(_subject.Text) || (condition == FactoryRuleCondition.RelativeElement &&
            (string.IsNullOrWhiteSpace(_neighbor.Text) || !TransportShape.TryCoordinate(_offset.Text, out offset))))
        {
            showStatus("Informe o alvo, um elemento para comparar e a posição em X,Y,Z.");
            return;
        }

        var rules = (session.Physics.FactoryRules ?? Array.Empty<FactoryRule>()).ToList();
        var selected = _list.GetSelectedItems();
        var effect = (FactoryRuleEffect)_effect.Selected;
        bool setsDrop = effect == FactoryRuleEffect.SetDropSightHeight;
        bool heightEdited = _dropHeight.TryReadEditedInteger(out int enteredHeight);
        int? dropHeight = setsDrop ? enteredHeight : null;
        var headings = _headings.Where(pair => pair.Value.ButtonPressed).Select(pair => pair.Key).ToArray();
        var rule = new FactoryRule(
            NormalizeRuleRef(_subject.Text),
            offset,
            condition == FactoryRuleCondition.RelativeElement ? NormalizeRuleRef(_neighbor.Text) :
                setsDrop ? (string.IsNullOrWhiteSpace(_dropReceiver.Text) ? "*" : NormalizeRuleRef(_dropReceiver.Text)) : "",
            _condition.Selected == 0,
            effect,
            condition,
            effect == FactoryRuleEffect.DisableRecipe || headings.Length == 0 ? null : headings,
            dropHeight);
        if (selected.Length > 1)
        {
            var previous = rules[selected[0]];
            session.ReplaceRulesBatch(selected.ToDictionary(index => index, index => EditRule(rules[index])));
            return;

            FactoryRule EditRule(FactoryRule original)
            {
                var nextEffect = CatalogEdits.Value(previous.Effect, rule.Effect, original.Effect);
                var nextCondition = CatalogEdits.Value(previous.Condition, rule.Condition, original.Condition);
                if (nextEffect is not (FactoryRuleEffect.BlockTransfer or FactoryRuleEffect.ForbidPlacement) &&
                    nextCondition == FactoryRuleCondition.RelativeElement) nextCondition = FactoryRuleCondition.Always;
                bool usesReceiver = nextCondition == FactoryRuleCondition.RelativeElement || nextEffect == FactoryRuleEffect.SetDropSightHeight;
                string receiver = CatalogEdits.Value(previous.NeighborId, rule.NeighborId, original.NeighborId);
                return new FactoryRule(CatalogEdits.Value(previous.SubjectId, rule.SubjectId, original.SubjectId),
                    nextCondition == FactoryRuleCondition.RelativeElement
                        ? CatalogEdits.Value(previous.RelativeCell, rule.RelativeCell, original.RelativeCell) : GridCoord3D.Zero,
                    usesReceiver ? (receiver.Length == 0 ? "*" : receiver) : "",
                    nextCondition == FactoryRuleCondition.RelativeElement && CatalogEdits.Value(previous.WhenPresent, rule.WhenPresent, original.WhenPresent),
                    nextEffect, nextCondition,
                    nextEffect == FactoryRuleEffect.DisableRecipe ? null : CatalogEdits.Set(previous.Headings ?? [], rule.Headings ?? [], original.Headings ?? []),
                    nextEffect == FactoryRuleEffect.SetDropSightHeight
                        ? (heightEdited || previous.Effect != rule.Effect ? dropHeight : original.DropSightHeight) ?? 1 : null);
            }
        }
        int index = selected.Length == 0 ? rules.Count : selected[0];
        if (index == rules.Count) rules.Add(rule);
        else rules[index] = rule;
        session.ConfigurePhysics(session.Physics with { FactoryRules = rules });
        Refresh();
        _list.Select(index);
        showStatus("Regra da fábrica salva.");
    }

    internal static string NormalizeRuleRef(string text)
    {
        var trimmed = text.Trim();
        if (trimmed == "*") return "*";
        return TagSet.IsTagToken(trimmed) ? TagSet.NormalizeTag(trimmed) : TagSet.NormalizeId(trimmed);
    }

    private void Delete()
    {
        var selected = _list.GetSelectedItems();
        if (selected.Length == 0) return;
        var rules = session.Physics.FactoryRules!.ToList();
        foreach (int index in selected.OrderDescending()) rules.RemoveAt(index);
        session.ReplaceRulesBatch(rules, $"Excluir {selected.Length} regra(s)");
        Refresh();
        Clear();
        showStatus("Regra removida.");
    }

    private void MoveRule(int direction)
    {
        var selected = _list.GetSelectedItems().ToHashSet();
        var rules = session.Physics.FactoryRules?.ToList();
        if (rules is null || selected.Count == 0) return;
        foreach (int index in selected.OrderBy(index => -direction * index).ToArray())
        {
            int target = index + direction;
            if (target < 0 || target >= rules.Count || selected.Contains(target)) continue;
            (rules[index], rules[target]) = (rules[target], rules[index]);
            selected.Remove(index);
            selected.Add(target);
        }
        session.ReplaceRulesBatch(rules, "Reordenar regras");
        _list.DeselectAll();
        foreach (int index in selected) _list.Select(index, single: false);
        LoadSelection();
    }

    private void Clear()
    {
        _list.DeselectAll();
        _subject.Text = "";
        _neighbor.Text = "";
        _dropReceiver.Text = "";
        _dropHeight.Load(1);
        _offset.Text = "0,0,-1";
        foreach (var check in _headings.Values) check.ButtonPressed = false;
        _syncCondition?.Invoke();
    }

    private static OptionButton MakeOption(params string[] choices)
    {
        var option = new OptionButton { ClipText = true, FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 44) };
        foreach (string choice in choices) option.AddItem(choice);
        return option;
    }

    private static void AddButton(Container parent, string text, Action click, string description)
    {
        var button = new Button { Text = text, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, TooltipText = description };
        button.Pressed += click;
        parent.AddChild(button);
    }
}
