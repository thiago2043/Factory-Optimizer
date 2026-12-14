using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using Godot;

namespace FactoryOptimizer.Godot.UI;

internal sealed class FactoryRulesTab(FactorySession session, Action<string> showStatus)
{
    private ItemList _list = null!;
    private OptionButton _effect = null!;
    private OptionButton _condition = null!;
    private LineEdit _subject = null!;
    private LineEdit _offset = null!;
    private LineEdit _neighbor = null!;
    private readonly Dictionary<Direction3D, CheckBox> _headings = new();
    private IReadOnlyList<FactoryRule> _shownRules = Array.Empty<FactoryRule>();
    private Action? _syncCondition;

    public Control BuildTab()
    {
        var (scroll, box) = CatalogEditorTabs.CreateScrollTab("FactoryRules");
        _list = new ItemList { CustomMinimumSize = new Vector2(0, 105) };
        _list.ItemSelected += index => LoadRule((int)index);
        box.AddChild(_list);

        AddLabel("Ação");
        _effect = MakeOption(
            "Bloquear transferência",
            "Proibir posicionamento",
            "Desativar receita",
            "Inverter prioridade das saídas",
            "Exigir entrada encostada na saída");
        box.AddChild(_effect);
        AddLabel("Elemento-alvo");
        _subject = new LineEdit { PlaceholderText = "ID do alvo, @tag (ex: @miner) ou * para todos" };
        box.AddChild(_subject);
        AddLabel("Quando aplicar");
        _condition = MakeOption("Se o elemento estiver presente", "Se o elemento estiver ausente", "Sempre", "Na grade 2D", "Na grade 3D");
        box.AddChild(_condition);
        var positionFields = new VBoxContainer();
        positionFields.AddChild(new Label { Text = "Posição relativa ao alvo (X,Y,Z)", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        _offset = new LineEdit { PlaceholderText = "Ex.: 0,0,-1", Text = "0,0,-1" };
        positionFields.AddChild(_offset);
        _neighbor = new LineEdit { PlaceholderText = "ID do elemento, @tag ou * para qualquer um" };
        positionFields.AddChild(_neighbor);
        box.AddChild(positionFields);
        var headingFields = new VBoxContainer();
        headingFields.AddChild(new Label { Text = "Direção no mapa (nenhuma marcada = todas)", AutowrapMode = TextServer.AutowrapMode.WordSmart });
        var headingGrid = new GridContainer { Columns = 2 };
        foreach (var (direction, title) in new[]
        {
            (Direction3D.North, "Norte"), (Direction3D.East, "Leste"),
            (Direction3D.South, "Sul"), (Direction3D.West, "Oeste")
        })
        {
            var check = new CheckBox { Text = title, CustomMinimumSize = new Vector2(0, 40) };
            _headings.Add(direction, check);
            headingGrid.AddChild(check);
        }
        headingFields.AddChild(headingGrid);
        box.AddChild(headingFields);

        void SyncCondition()
        {
            bool production = _effect.Selected == (int)FactoryRuleEffect.DisableRecipe;
            bool canUseNeighbors = !production
                && _effect.Selected != (int)FactoryRuleEffect.ReverseOutputPriority
                && _effect.Selected != (int)FactoryRuleEffect.RequireAdjacentInput;
            _condition.SetItemDisabled(0, !canUseNeighbors);
            _condition.SetItemDisabled(1, !canUseNeighbors);
            if (!canUseNeighbors && _condition.Selected < 2) _condition.Select(2);
            positionFields.Visible = _condition.Selected < 2;
            headingFields.Visible = !production;
        }
        _syncCondition = SyncCondition;
        _effect.ItemSelected += _ => SyncCondition();
        _condition.ItemSelected += _ => SyncCondition();
        var actions = new GridContainer { Columns = 2 };
        AddButton(actions, "Salvar regra", SaveRule);
        AddButton(actions, "Nova regra", Clear);
        AddButton(actions, "Excluir regra", Delete);
        box.AddChild(actions);
        FactorySnapshotOverlay.Attach(scroll, session, showStatus);
        return scroll;

        void AddLabel(string text) => box.AddChild(new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart });
    }

    public void Refresh()
    {
        var rules = session.Physics.FactoryRules ?? Array.Empty<FactoryRule>();
        if (_shownRules.SequenceEqual(rules)) return;
        _shownRules = rules;
        _list.Clear();
        foreach (var rule in rules)
            _list.AddItem($"{rule.SubjectId} · {_effect.GetItemText((int)rule.Effect)}");
    }

    private void LoadRule(int index)
    {
        var rule = session.Physics.FactoryRules![index];
        _effect.Select((int)rule.Effect);
        _condition.Select(rule.Condition == FactoryRuleCondition.RelativeElement ? (rule.WhenPresent ? 0 : 1) : (int)rule.Condition + 1);
        _subject.Text = rule.SubjectId;
        _offset.Text = $"{rule.RelativeCell.X},{rule.RelativeCell.Y},{rule.RelativeCell.Z}";
        _neighbor.Text = rule.NeighborId;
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
        var headings = _headings.Where(pair => pair.Value.ButtonPressed).Select(pair => pair.Key).ToArray();
        var rule = new FactoryRule(
            NormalizeRuleRef(_subject.Text),
            offset,
            condition == FactoryRuleCondition.RelativeElement ? NormalizeRuleRef(_neighbor.Text) : "",
            _condition.Selected == 0,
            effect,
            condition,
            effect == FactoryRuleEffect.DisableRecipe || headings.Length == 0 ? null : headings);
        int index = selected.Length == 0 ? rules.Count : selected[0];
        if (index == rules.Count) rules.Add(rule);
        else rules[index] = rule;
        session.ConfigurePhysics(session.Physics with { FactoryRules = rules });
        Refresh();
        _list.Select(index);
        showStatus("Regra da fábrica salva.");
    }

    private static string NormalizeRuleRef(string text)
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
        rules.RemoveAt(selected[0]);
        session.ConfigurePhysics(session.Physics with { FactoryRules = rules });
        Refresh();
        Clear();
        showStatus("Regra removida.");
    }

    private void Clear()
    {
        _list.DeselectAll();
        _subject.Text = "";
        _neighbor.Text = "";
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

    private static void AddButton(Container parent, string text, Action click)
    {
        var button = new Button { Text = text, ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        button.Pressed += click;
        parent.AddChild(button);
    }
}