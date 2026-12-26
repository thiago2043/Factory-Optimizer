using Godot;

namespace FactoryOptimizer.Godot.UI;

internal sealed class FormNumber
{
    private readonly SpinBox _field;
    private (double Displayed, double Original)? _loaded;
    private bool _pendingText;
    private string? _typedText;
    private bool _editedValue;

    public FormNumber(SpinBox field)
    {
        _field = field;
        field.GetLineEdit().TextChanged += text =>
        {
            _pendingText = true;
            _typedText = text;
        };
        field.ValueChanged += _ =>
        {
            _loaded = null;
            _pendingText = false;
            _editedValue = true;
        };
    }

    public void Load(double value)
    {
        _field.SetValueNoSignal(value);
        _loaded = (_field.Value, value);
        _pendingText = false;
        _typedText = null;
        _editedValue = false;
    }

    public double Read()
    {
        // O SpinBox pode atualizar o texto depois de carregar Value. Só releia texto digitado.
        if (_pendingText)
        {
            _pendingText = false;
            _field.Apply();
        }

        // O cadastro pode ter mais precisão do que o passo do controle.
        return _loaded is { } loaded && loaded.Displayed == _field.Value ? loaded.Original : _field.Value;
    }

    public bool TryReadEditedInteger(out int value)
    {
        value = (int)Read();
        // Digitar o valor exibido também é uma edição quando o campo controla várias saídas.
        return _editedValue || (int.TryParse(_typedText, out int typed) && typed == value);
    }

    public void LoadIntegerSelection(IEnumerable<int> values)
    {
        var distinct = values.Distinct().Take(2).ToArray();
        _field.Suffix = distinct.Length > 1 ? "(misto)" : "";
        Load(distinct.Length > 0 ? distinct[0] : -1);
    }
}
