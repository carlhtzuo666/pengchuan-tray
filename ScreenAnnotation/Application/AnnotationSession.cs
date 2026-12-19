namespace PengchuanTray.ScreenAnnotation.Application;

using PengchuanTray.ScreenAnnotation.Domain;

/// <summary>
/// 批注会话用例：维护标记列表、选中项与撤销/重做历史（上限 50 步）。
/// 说明文字与笔迹分开管理——撤销/重做只回滚笔迹与标记结构，按序号保留已填写的说明，
/// 避免用户撤销一笔时把刚写好的说明也丢掉。
/// </summary>
internal sealed class AnnotationSession
{
    public const int MaxHistory = 50;
    private const int MinHistoryKeep = 0;

    private readonly List<List<AnnotationMark>> _undo = new();
    private readonly List<List<AnnotationMark>> _redo = new();
    private readonly AnnotationDocument _document;

    public AnnotationSession(AnnotationDocument document)
    {
        _document = document;
    }

    public AnnotationDocument Document => _document;

    /// <summary>当前选中的标记下标；-1 表示没有选中。</summary>
    public int SelectedIndex { get; private set; } = -1;

    public AnnotationMark? SelectedMark =>
        SelectedIndex >= 0 && SelectedIndex < _document.Marks.Count ? _document.Marks[SelectedIndex] : null;

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>标记列表、选中项或说明文字变化时触发（同步回调）。</summary>
    public event Action? Changed;

    /// <summary>新增一个标记（一次落笔即一个标记）并自动选中它。</summary>
    public AnnotationMark AddMark(AnnotationShape shape)
    {
        PushUndo();
        var mark = new AnnotationMark { Index = _document.Marks.Count + 1 };
        mark.Shapes.Add(shape);
        _document.Marks.Add(mark);
        SelectedIndex = _document.Marks.Count - 1;
        Changed?.Invoke();
        return mark;
    }

    /// <summary>
    /// 语音转录的目标标记：有选中就写入选中项，否则写入最后一个；一个标记都没有时
    /// 自动创建「标记 1」（规范 §④：语音目标=当前选中标记，无标记时自动创建）。
    /// </summary>
    public AnnotationMark EnsureNoteTarget()
    {
        if (_document.Marks.Count == 0)
        {
            PushUndo();
            _document.Marks.Add(new AnnotationMark { Index = 1 });
            SelectedIndex = 0;
            Changed?.Invoke();
            return _document.Marks[0];
        }
        if (SelectedIndex < 0 || SelectedIndex >= _document.Marks.Count)
        {
            SelectedIndex = _document.Marks.Count - 1;
            Changed?.Invoke();
        }
        return _document.Marks[SelectedIndex];
    }

    /// <summary>切换选中标记（-1 表示取消选中）。</summary>
    public void Select(int index)
    {
        if (index < -1 || index >= _document.Marks.Count || index == SelectedIndex)
        {
            return;
        }
        SelectedIndex = index;
        Changed?.Invoke();
    }

    /// <summary>更新指定标记的说明文字（不进入撤销栈）。</summary>
    public void SetNote(int index, string? note)
    {
        if (index < 0 || index >= _document.Marks.Count)
        {
            return;
        }
        var text = note ?? string.Empty;
        if (_document.Marks[index].Note == text)
        {
            return;
        }
        _document.Marks[index].Note = text;
        Changed?.Invoke();
    }

    /// <summary>即时删除一个标记（按规范不确认、不进撤销栈），后续序号重排。</summary>
    public void DeleteMark(int index)
    {
        if (index < 0 || index >= _document.Marks.Count)
        {
            return;
        }
        _document.Marks.RemoveAt(index);
        Renumber();
        if (_document.Marks.Count == 0)
        {
            SelectedIndex = -1;
        }
        else if (SelectedIndex > index)
        {
            SelectedIndex--;
        }
        else if (SelectedIndex >= _document.Marks.Count)
        {
            SelectedIndex = _document.Marks.Count - 1;
        }
        Changed?.Invoke();
    }

    /// <summary>清除当前选中标记的全部笔迹（可撤销；没有笔迹时不产生历史）。</summary>
    public bool ClearSelectedMark()
    {
        var mark = SelectedMark;
        if (mark is null || mark.Shapes.Count == 0)
        {
            return false;
        }
        PushUndo();
        mark.Shapes.Clear();
        Changed?.Invoke();
        return true;
    }

    public bool Undo()
    {
        if (_undo.Count == 0)
        {
            return false;
        }
        _redo.Add(Snapshot());
        Restore(_undo[^1]);
        _undo.RemoveAt(_undo.Count - 1);
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0)
        {
            return false;
        }
        _undo.Add(Snapshot());
        Restore(_redo[^1]);
        _redo.RemoveAt(_redo.Count - 1);
        Changed?.Invoke();
        return true;
    }

    private List<AnnotationMark> Snapshot() => _document.Marks.Select(m => m.Clone()).ToList();

    /// <summary>记录一次历史快照；超过上限时丢弃最早的一条。</summary>
    private void PushUndo()
    {
        _undo.Add(Snapshot());
        if (_undo.Count > MaxHistory)
        {
            _undo.RemoveAt(MinHistoryKeep);
        }
        _redo.Clear();
    }

    /// <summary>还原快照：说明文字按序号沿用当前文本，并重新编号。</summary>
    private void Restore(List<AnnotationMark> snapshot)
    {
        var notes = _document.Marks.Select(m => m.Note).ToList();
        for (var i = 0; i < snapshot.Count; i++)
        {
            if (i < notes.Count)
            {
                snapshot[i].Note = notes[i];
            }
            snapshot[i].Index = i + 1;
        }
        _document.Marks = snapshot;
        if (_document.Marks.Count == 0)
        {
            SelectedIndex = -1;
        }
        else if (SelectedIndex < 0 || SelectedIndex >= _document.Marks.Count)
        {
            SelectedIndex = _document.Marks.Count - 1;
        }
    }

    private void Renumber()
    {
        for (var i = 0; i < _document.Marks.Count; i++)
        {
            _document.Marks[i].Index = i + 1;
        }
    }
}
