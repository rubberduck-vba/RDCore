using Avalonia.Threading;
using RDCore.External.Automation;
using RDCore.Forms.Avalonia.Controls;
using RDCore.Forms.Avalonia.Rendering;
using RDCore.Forms.Menus;
using RDCore.Forms.Model;
using RDCore.Forms.Porting;
using RDCore.SDK.Runtime;
using Model = RDCore.Forms.Model;

namespace RDCore.External.Forms.RDForms;

// the handle of one of a form's components, the form itself included: the object the automation server answers for, one to a component, so that a program that
// asks for a control twice gets the same object.
internal sealed class RDFormsObject(RDFormsForm form, ComponentInstance component)
{
    public RDFormsForm Form { get; } = form;

    public ComponentInstance Component { get; } = component;

    // the class a VB6 form's code knows the component by (VB.TextBox), a scroll bar's by its orientation; none where VB6 has no such class. It is read as the
    // handle is made, on the UI thread: TypeName and TypeOf ask from the program's own.
    public TypePort? VisualBasicClass { get; } = FormsPortMap.VB6.LegacyTypeOf(component);

    public bool IsForm => ReferenceEquals(Component, Form.Model.Root);

    // the object a MultiPage's Pages hands out, made as the program first asks for it. Read on the UI thread only.
    private RDFormsPages? _pages;

    public RDFormsPages PagesAs(Pages pages) => _pages ??= new RDFormsPages(this, pages);

    // the objects its Margin or its Padding, and its Controls, hand out: one to each, made as the program first asks for it. Read on the UI thread only.
    private Dictionary<PropertyDefinition, RDFormsMargin>? _margins;
    private RDFormsContained? _contained;

    public RDFormsMargin MarginOf(PropertyDefinition<ControlMargin> property)
    {
        if (!(_margins ??= []).TryGetValue(property, out var margin))
        {
            margin = new RDFormsMargin(this, property);
            _margins[property] = margin;
        }

        return margin;
    }

    public RDFormsContained ContainedAs(ContainerControls held) => _contained ??= new RDFormsContained(this, held);

    public override string ToString() => Component.ToString();
}

// a form hosted in an RDForms window: its model, its window, the handles of its components, and where their events go. Made and used on the UI thread only.
internal sealed class RDFormsForm : IComponentEventSink
{
    private readonly Dictionary<ComponentInstance, RDFormsObject> _handles = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ComponentInstance, IAutomationEventSink> _sinks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, RDFormsArray> _arrays = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, IAutomationEventSink> _arraySinks = new(ReferenceEqualityComparer.Instance);
    private readonly ILetCoercion _letCoercion;
    private DispatcherFrame? _modal;
    private RDFormsFormWindow? _window;

    // `program` is the RDForms program of the form's own program: another program's window taking the activation raises nothing on this one.
    public RDFormsForm(Model.FormDefinition model, CodeUnit unit, RDFormsProgram program, ILetCoercion letCoercion)
    {
        Model = model;
        Unit = unit;
        Program = program;
        _letCoercion = letCoercion;
        _window = new RDFormsFormWindow(model, letCoercion) { UnloadRequestHandler = AskToUnload, Program = program };
        ShowCommonDialog = (dialog, method, given) => Window.ShowCommonDialogAsync(dialog, method, given);
        RDFormsControl.SetEventSink(Window, this);
        Handle = HandleOf(model.Root);
        Controls = new RDFormsControls(this);
        Items = new RDFormsItemHandles(this);
        model.ControlRemoved += (_, removed) => Forget(removed.Control);
        FormMenu.Of(model.Root).ItemUnloaded += (_, unloaded) => Forget(unloaded.Item.Component);
    }

    public Model.FormDefinition Model { get; }

    // the unit the form's program reads and writes its components' positions and sizes in; the model holds them in pixels.
    public CodeUnit Unit { get; }

    // whether the form is a VB6 form RDForms renders in place, whose code names its classes as VB's (VB.TextBox); an RDForms form's code names them
    // as RDForms' (RDForms.TextBox).
    public bool IsVisualBasic { get; init; }

    // whether the program that made the form runs unattended: the form shows no dialog, which nobody would answer.
    public bool IsUnattended { get; init; }

    // the program the form is an object of, whose calls the form's events are the answer to (RDFormsUI.IsInCallOf).
    public RDFormsProgram Program { get; }

    // the form's window, until the form is destroyed: the program can hold the form's object for as long as it runs, in a cycle of references for one, and its
    // window is not to stay for that.
    public RDFormsFormWindow Window => _window ?? throw RDFormsAutomationServer.Destroyed(Handle);

    // what shows a CommonDialog's dialog, the system's: the window, or a test's stand-in.
    public Func<ComponentInstance, MethodDefinition, IReadOnlyList<FormValue?>, Task<bool>> ShowCommonDialog { get; set; }

    public RDFormsObject Handle { get; }

    // the form's Controls collection.
    public RDFormsControls Controls { get; }

    // the items its components hold as data, as its program has them.
    public RDFormsItemHandles Items { get; }

    // the program's pictures that its components' picture properties hold.
    public RDFormsPictures Pictures { get; } = new();

    // the fonts its components' Font properties hand out.
    public RDFormsFonts Fonts { get; } = new();

    public bool IsDestroyed { get; private set; }

    public RDFormsObject HandleOf(ComponentInstance component)
    {
        if (!_handles.TryGetValue(component, out var handle))
        {
            handle = new RDFormsObject(this, component);

            // a removed control can still be asked for, by the focus that leaves it: the form does not keep it for that.
            if (RDFormsAutomationServer.IsPlaced(handle))
            {
                _handles[component] = handle;
            }
        }

        return handle;
    }

    // a control was removed from the form, with those in it: what the form keeps for each goes, or a program that adds and removes controls would pile them up.
    // A program that has one's object keeps it.
    private void Forget(ComponentInstance removed)
    {
        foreach (var component in removed.Descendants().Prepend(removed))
        {
            _ = _handles.Remove(component);
            _ = _sinks.Remove(component);
            Fonts.Forget(component);
            Pictures.Forget(component);
        }
    }

    // the handle of one of the form's control arrays, of menu items or of other controls, where it has one of that name.
    public RDFormsArray? ArrayOf(string name)
    {
        object? array = FormMenu.Of(Model.Root).ArrayOf(name) ?? (object?)Model.ArrayOf(name);
        if (array is null)
        {
            return null;
        }

        if (!_arrays.TryGetValue(array, out var handle))
        {
            handle = array is FormMenuArray menus ? new RDFormsMenuArray(this, menus) : new RDFormsControlArray(this, (FormControlArray)array);
            _arrays[array] = handle;
        }

        return handle;
    }

    public void Advise(ComponentInstance source, IAutomationEventSink sink) => _sinks[source] = sink;

    public void Unadvise(ComponentInstance source) => _sinks.Remove(source);

    // where the events of an array's elements go, those a program loads included: each with its element's index first.
    public void Advise(RDFormsArray source, IAutomationEventSink sink) => _arraySinks[source.Source] = sink;

    public void Unadvise(RDFormsArray source) => _arraySinks.Remove(source.Source);

    // shown with the owner form's window as its owner when it has one: only a window not shown yet takes an owner, and only one that is another form's window, shown
    // (Avalonia's Show refuses a closed owner and the window itself). A form owned is placed over its owner, and closed with it (UnloadMode vbFormOwner).
    public void Show(RDFormsForm? owner)
    {
        if (owner is { IsDestroyed: false } && !ReferenceEquals(owner, this) && owner.Window.IsVisible && !Window.IsVisible)
        {
            Window.Show(owner.Window);
        }
        else
        {
            Window.Show();
        }
    }

    // shown modal: the other windows of the form host wait, and so does the call, on a frame of the UI thread's own that hiding the form ends.
    public void ShowModal(IEnumerable<RDFormsForm> others, RDFormsForm? owner)
    {
        // this window takes input while it is modal, even if an outer modal form or an open dialog had disabled it, and then goes back to that state.
        // Each window is asked for once: the program can destroy any of the forms before this returns.
        var window = Window;
        var enabled = window.IsEnabled;
        window.IsEnabled = true;
        var waiting = others.Select(other => other.Window).Where(other => other.IsEnabled).ToList();
        foreach (var other in waiting)
        {
            other.IsEnabled = false;
        }

        try
        {
            // the window raises its first Resize inside Show, and a handler of it can hide the form before the frame is there to end.
            var frame = new DispatcherFrame();
            _modal = frame;
            Show(owner);
            if (frame.Continue && window.IsVisible)
            {
                Dispatcher.UIThread.PushFrame(frame);
            }
        }
        finally
        {
            _modal = null;
            window.IsEnabled = enabled;
            foreach (var other in waiting)
            {
                other.IsEnabled = true;
            }
        }
    }

    public void Hide()
    {
        // a modal Show returns even when the window fails as it is hidden.
        try
        {
            Window.Hide();
        }
        finally
        {
            EndModal();
        }
    }

    public void Destroy()
    {
        if (IsDestroyed)
        {
            return;
        }

        IsDestroyed = true;
        EndModal();
        _sinks.Clear();
        Pictures.ReleaseAll();
        Fonts.ReleaseAll();
        var window = Window;
        RDFormsControl.SetEventSink(window, null);

        // what the close leaves to draw holds the window until it is drawn (RDFormsUI.FinishClosing). Avalonia puts a draw after the input where it handled none
        // for a second, as while a program runs, but never a layout. A window that was never shown had none to ask for again: it is given one, which lays
        // nothing out, since it is not visible.
        if (!window.IsVisible && !window.IsArrangeValid)
        {
            window.Measure(default);
            window.Arrange(default);
        }

        window.InvalidateArrange();

        // closed from code, the window raises nothing: the program has unloaded the form already.
        try
        {
            window.Close();
        }
        finally
        {
            _window = null;
        }
    }

    private void EndModal()
    {
        if (_modal is { } frame)
        {
            frame.Continue = false;
        }
    }

    // an event of one of the form's components, raised on the UI thread: the sink of the component hears it, and what its handlers left in the arguments is what the
    // control reads back.
    public void Raise(ComponentInstance source, EventDefinition definition, FormValue[] arguments)
    {
        if (RDFormsUI.Keep(() => RaiseKept(source, definition, arguments)))
        {
            return;
        }

        // a VB6 form that is not ported is shown by the same controls, and hears the events VB6 raises, under VB6's names: Text1_Change, Check1_Click, and no Change
        // where VB6 has none or for a choice, and no event VB6 does not declare, such as Validated. An RDForms form hears the events its control's class declares, and
        // nothing else.
        var name = IsVisualBasic
            ? FormsPortMap.VB6.LegacyNameOf(source, definition)
            : source.Class.Events.Any(declared => declared.Name == definition.Name) ? definition.Name : null;
        if (name is null)
        {
            return;
        }

        // an element of an array raises its events to the array's sink, with its index before the event's own arguments, as VB6 calls the array's handler.
        var first = 0;
        object? element = null;
        if (!_sinks.TryGetValue(source, out var sink))
        {
            if (source is not { Index: { } index }
                || (source.Class == ComponentClasses.Menu ? FormMenuItem.Of(source).Array : (object?)Model.ArrayOf(source.Name)) is not { } array
                || !_arraySinks.TryGetValue(array, out sink))
            {
                return;
            }

            first = 1;
            element = (short)index;
        }

        object?[] raised = [.. first == 1 ? [element] : Array.Empty<object?>(), .. arguments.Select(argument => RDFormsValues.ToNeutral(argument, this, source))];
        RDFormsUI.Raise(sink, name, raised, Program);
        for (var index = 0; index < arguments.Length; index++)
        {
            arguments[index] = RDFormsValues.FromNeutral(raised[first + index], arguments[index], _letCoercion);
        }
    }

    // an event kept while a call waited for the clipboard: the program can have destroyed the form since.
    private void RaiseKept(ComponentInstance source, EventDefinition definition, FormValue[] arguments)
    {
        if (!IsDestroyed)
        {
            Raise(source, definition, arguments);
        }
    }

    // the window was asked to close, by its user, the desktop or its owner (the UnloadMode says which): closing a form is the program's to decide and to do, as Unload
    // does, so the window stays open and raises nothing, and the program is asked. A form no program listens to has nothing to ask, and closes.
    private void AskToUnload(int mode)
    {
        if (IsDestroyed || RDFormsUI.Keep(() => AskToUnload(mode)))
        {
            return;
        }

        if (!_sinks.TryGetValue(Model.Root, out var sink))
        {
            Window.Close();
            return;
        }

        RDFormsUI.Raise(sink, FormWindowEvents.Close, [(short)mode], Program);
    }
}
