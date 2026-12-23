using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using LyricGloss.Core.Translation;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;

namespace LyricGloss.Settings;

/// <summary>
/// 「模型」那一行：可以自己填、也可以从拉回来的列表里选的下拉框，加上底下一句说明。
/// 只管界面；什么时候去拉、向谁拉在 SettingsWindow.Engine.cs。
///
/// 换列表时 ComboBox 会把选中项连同文字一起清掉，所以每次都是「记下文字 → 换列表 → 放回去」。
/// 中间那一下文字是空的，<see cref="IsUpdating"/> 告诉外面别把它当成用户清空了模型。
/// </summary>
internal sealed class ModelPicker
{
    /// <summary>两处「模型」共用的详细说明。换模型是要花钱的事，得让人先知道。</summary>
    public const string SwitchDetails =
        "译文是按模型分开存的：换了模型之后，以前译过的歌再放到时会用新模型重译一遍，换回来则直接用原来的。"
        + "当前这首不会自动重译，想马上看到效果就点托盘里的「重译当前曲」。点开列表之后可以直接打字筛选。";

    private readonly ComboBox _combo;
    private readonly TextBlock _note;
    private readonly Button _refresh;
    private readonly Brush _quiet;
    private readonly Brush _warning;
    private ModelList _list = new([]);

    /// <summary>用户自己改了模型（打字或选中）。</summary>
    public event Action? Changed;

    public ModelPicker(ComboBox combo, TextBlock note, Button refresh, Brush quiet, Brush warning)
    {
        (_combo, _note, _refresh, _quiet, _warning) = (combo, note, refresh, quiet, warning);

        // 每次点开都从整张列表开始：留着上次的筛选结果，会以为服务商只有这几个。
        _combo.DropDownOpened += (_, _) => Fill(string.Empty);
        _combo.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => OnTextChanged()));
    }

    public bool IsUpdating { get; private set; }

    public string Text => _combo.Text.Trim();

    /// <summary>列表里现在有几个（测试用）。</summary>
    internal int Count => _list.Models.Count;

    /// <summary>换一家：值和列表都换成它的。</summary>
    public void Reset(string model, string note)
    {
        _list = new ModelList([]);
        Quietly(() =>
        {
            _combo.ItemsSource = null;
            _combo.Text = model;
        });
        Say(note);
    }

    public void ShowBusy(string who)
    {
        _refresh.IsEnabled = false;
        Say($"正在读取 {who} 的模型列表…");
    }

    /// <summary>没去拉（Key 还没填之类），说明为什么。</summary>
    public void ShowIdle(string note)
    {
        _refresh.IsEnabled = true;
        Say(note);
    }

    public void Show(ModelList list, bool blankIsFine)
    {
        _refresh.IsEnabled = true;
        if (list.Error is not null)
        {
            // 已经有一份列表就留着：刷新失败不该把能选的变没。
            Say($"{list.Error}。模型名也可以自己填。", warn: true);
            return;
        }

        _list = list;
        Fill(string.Empty);
        Describe(blankIsFine);
    }

    /// <summary>按此刻填的模型重写底下那句话。</summary>
    public void Describe(bool blankIsFine)
    {
        if (_list.Models.Count == 0)
        {
            Say("列表是空的。模型名可以自己填。", warn: true);
            return;
        }

        var found = $"读到 {_list.Models.Count} 个模型{(_list.Models[0].Released is null ? "" : "，新的在前")}";
        var model = Text;
        if (model.Length == 0) Say(blankIsFine ? found + "。" : found + "，从里面选一个才能翻译。", warn: !blankIsFine);
        else if (_list.Knows(model)) Say(found + "。");
        else Say($"{found}，但「{model}」不在里面：眼下也许还能用，随时可能停，建议换成列表里的。", warn: true);
    }

    private void OnTextChanged()
    {
        if (IsUpdating) return;
        Changed?.Invoke();

        // 从列表里选中的（点的、方向键走到的）不是在打字，别拿它去筛 —— 一筛列表只剩这一条，方向键就走不动了。
        if (_combo.SelectedItem is ModelInfo chosen && chosen.Id == _combo.Text) return;
        if (_combo.IsDropDownOpen) Fill(_combo.Text);
    }

    /// <summary>按打的字筛：空格分开的每一截都要出现，不分大小写。</summary>
    internal static IReadOnlyList<ModelInfo> Filter(IReadOnlyList<ModelInfo> models, string typed)
    {
        var words = typed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length == 0
            ? models
            : [.. models.Where(m => words.All(w => m.Id.Contains(w, StringComparison.OrdinalIgnoreCase)
                                                   || m.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    private void Fill(string filter)
    {
        var items = Filter(_list.Models, filter);
        Quietly(() =>
        {
            var text = _combo.Text;
            var box = _combo.Template?.FindName("PART_EditableTextBox", _combo) as TextBox;
            var caret = (box?.SelectionStart ?? 0, box?.SelectionLength ?? 0);

            _combo.ItemsSource = items;
            _combo.SelectedItem = items.FirstOrDefault(m => m.Id == text);
            _combo.Text = text;
            box?.Select(caret.Item1, caret.Item2);
        });
    }

    private void Quietly(Action change)
    {
        IsUpdating = true;
        try
        {
            change();
        }
        finally
        {
            IsUpdating = false;
        }
    }

    private void Say(string text, bool warn = false)
    {
        _note.Text = text;
        _note.Foreground = warn ? _warning : _quiet;
    }
}
