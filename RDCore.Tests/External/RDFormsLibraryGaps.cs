namespace RDCore.Tests.External;

/// <summary>
/// What <see cref="RDFormsLibraryAnswersTests"/> does not hold an object to, each with its reason. A line goes as its member is answered, or no longer declared:
/// the list only gets shorter.
/// </summary>
internal static class RDFormsLibraryGaps
{
    // the classes of which no RDForms form has an object.
    public static readonly Dictionary<string, string> NoObject = new()
    {
        ["Control"] = "a class for variables: every object of it is of a control's own class",
        ["MDIForm"] = "RDForms hosts no MDI form",
        ["PropertyPage"] = "RDForms hosts no property page",
        ["ReturnEffect"] = "an argument of the drag events, which no member gives",
        ["UserControl"] = "RDForms hosts no user control",
    };

    // the classes whose object a form does not give a program yet. Each is walked as soon as it does.
    public static readonly string[] NotGivenYet = ["Controls", "Margin"];

    // the program's session shows and hides a form, and not the object: the tests of a form's life are of these.
    public static bool IsNotCalled(string className, string member) => className == "Form" && member is "Show" or "Hide";

    // a property that refuses what the walk does to it, with the error that says why. The object has the member.
    public static bool IsRefusedOnPurpose(string member, int error) => (error & 0xFFFF, member) is
        // a control that is in no array has no index.
        (343, "Index")
        // a control's name is its variable's.
        or (382, "Name")
        // a menu with no menu above it is not checked, and a docked bar is placed by its form.
        or (387, "Checked" or "Left" or "Width")
        // a list's text is asked for by its index.
        or (449, "List")
        // no file is selected, and the walk assigns that back.
        or (53, "FileName");

    // declared and not answered.
    public static bool Has(string className, string member)
        => Members.TryGetValue(member, out var classes) && classes.Split(' ').Contains(className, StringComparer.Ordinal);

    // each member with the classes that declare it and do not answer it.
    private static readonly Dictionary<string, string> Members = new(StringComparer.OrdinalIgnoreCase)
    {
        // not given to a program, or not taken back: a control's margins, its anchors as a sum, and the controls in a container.
        ["Anchor"] = "CheckBox ComboBox CommandButton Data DataGrid DirListBox DockPanel DriveListBox FileListBox Frame GridPanel Image Label ListBox "
            + "MultiPage OptionButton PictureBox ProgressBar ScrollBar Shape SpinButton StackPanel StatusBar TabStrip TextBox ToggleButton TreeView WrapPanel",
        ["Controls"] = "DockPanel Frame GridPanel Page StackPanel WrapPanel",
        ["Margin"] = "CheckBox ComboBox CommandButton Data DataGrid DirListBox DockPanel DriveListBox FileListBox Frame GridPanel Image Label ListBox "
            + "MultiPage OptionButton PictureBox ProgressBar ScrollBar Shape SpinButton StackPanel StatusBar TabStrip TextBox ToggleButton TreeView WrapPanel",
        ["Padding"] = "DockPanel GridPanel StackPanel WrapPanel",
        // a control bound to a field of a database, and a Data control's own recordset.
        ["Database"] = "Data",
        ["DataChanged"] = "CheckBox ComboBox Image Label ListBox PictureBox TextBox",
        ["DataField"] = "CheckBox ComboBox Image Label ListBox PictureBox TextBox",
        ["DataFormat"] = "CheckBox ComboBox Image Label ListBox PictureBox TextBox",
        ["DataMember"] = "CheckBox ComboBox Image Label ListBox PictureBox TextBox",
        ["DataSource"] = "CheckBox ComboBox Image Label ListBox PictureBox TextBox",
        ["EditMode"] = "Data",
        ["Recordset"] = "Data",
        // the columns of a list, and a value bound to a worksheet's cells.
        ["BoundColumn"] = "ComboBox ListBox",
        ["BoundValue"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["Column"] = "ComboBox ListBox",
        ["ColumnCount"] = "ComboBox ListBox",
        ["ColumnHeads"] = "ComboBox ListBox",
        ["ColumnWidths"] = "ComboBox ListBox",
        ["ControlSource"] = "CommandButton Frame Image Label MultiPage TabStrip",
        ["ListCursor"] = "ComboBox ListBox",
        ["ListStyle"] = "ComboBox",
        ["ListWidth"] = "ListBox",
        ["RowSource"] = "CheckBox CommandButton Frame Image Label MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["RowSourceType"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox "
            + "MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["TextColumn"] = "ComboBox ListBox",
        // dynamic data exchange.
        ["LinkExecute"] = "Label PictureBox TextBox",
        ["LinkItem"] = "Label PictureBox TextBox",
        ["LinkMode"] = "Form Label PictureBox TextBox",
        ["LinkPoke"] = "Label PictureBox TextBox",
        ["LinkRequest"] = "Label PictureBox TextBox",
        ["LinkSend"] = "Label PictureBox TextBox",
        ["LinkTimeout"] = "Label PictureBox TextBox",
        ["LinkTopic"] = "Form Label PictureBox TextBox",
        // what a program drags by hand or between applications.
        ["Drag"] = "CheckBox ComboBox CommandButton Data DirListBox DriveListBox FileListBox Frame "
            + "Image Label Line ListBox OptionButton PictureBox ScrollBar Shape TextBox",
        ["DragBehavior"] = "ComboBox TextBox",
        ["DragIcon"] = "CheckBox ComboBox CommandButton Frame Label OptionButton PictureBox ScrollBar TextBox",
        ["DragMode"] = "CheckBox ComboBox CommandButton Data DirListBox DriveListBox FileListBox "
            + "Frame Image Label ListBox OptionButton PictureBox ScrollBar TextBox",
        ["OLEDrag"] = "CheckBox ComboBox CommandButton Data DirListBox DriveListBox FileListBox Form Frame Image Label ListBox OptionButton PictureBox TextBox",
        ["OLEDragMode"] = "ComboBox DirListBox FileListBox Image ListBox PictureBox TextBox",
        ["OLEDropMode"] = "CheckBox ComboBox CommandButton Data DirListBox DriveListBox FileListBox "
            + "Form Frame Image Label ListBox OptionButton PictureBox TextBox",
        // help: the number of a topic, and the question mark button.
        ["HelpContextID"] = "CheckBox ComboBox CommandButton DirListBox DriveListBox FileListBox Form Frame Image "
            + "Label ListBox MultiPage OptionButton PictureBox ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["ShowWhatsThis"] = "CheckBox ComboBox CommandButton Data DirListBox DriveListBox FileListBox "
            + "Frame Image Label ListBox OptionButton PictureBox ScrollBar TextBox",
        ["WhatsThisButton"] = "Form",
        ["WhatsThisHelp"] = "Form",
        ["WhatsThisHelpID"] = "CheckBox ComboBox CommandButton DirListBox DriveListBox FileListBox "
            + "Frame Image ListBox OptionButton PictureBox ScrollBar TextBox",
        ["WhatsThisMode"] = "Form",
        // the system's handles and the picture of what is drawn.
        ["ClipControls"] = "Form Frame PictureBox",
        ["DrawBuffer"] = "Form",
        ["DrawMode"] = "Shape",
        ["HasDC"] = "Form PictureBox",
        ["hDC"] = "Form PictureBox",
        ["hWnd"] = "CheckBox ComboBox CommandButton DirListBox DriveListBox FileListBox Form Frame ListBox OptionButton PictureBox ScrollBar TextBox",
        ["Image"] = "Form PictureBox",
        ["Palette"] = "Form",
        ["PaletteMode"] = "Form",
        ["PrintForm"] = "Form",
        // a form's border, its place on the screen and in a parent form.
        ["ControlBox"] = "Form",
        ["MDIChild"] = "Form",
        ["Moveable"] = "Form",
        // the clipboard, undo and redo, of a container, a text box and a combo box.
        ["CanPaste"] = "ComboBox Form Frame Page TextBox",
        ["CanRedo"] = "Form Frame Page",
        ["CanUndo"] = "Form Frame Page",
        ["Copy"] = "Controls ComboBox Form Frame Page TextBox",
        ["Cut"] = "Controls ComboBox Form Frame Page TextBox",
        ["Paste"] = "ComboBox Form Frame Page TextBox",
        ["RedoAction"] = "Form Frame Page",
        ["UndoAction"] = "Form Frame Page",
        // what a container scrolls, and the size of its inside.
        ["Cycle"] = "Form Frame Page",
        ["KeepScrollBarsVisible"] = "Page",
        ["Repaint"] = "Page",
        ["ScaleHeight"] = "Frame Page",
        ["ScaleWidth"] = "Frame Page",
        ["Scroll"] = "Form Frame Page",
        ["ScrollBars"] = "Page",
        ["ScrollHeight"] = "Page",
        ["ScrollLeft"] = "Page",
        ["ScrollTop"] = "Page",
        ["ScrollWidth"] = "Page",
        ["VerticalScrollBarSide"] = "Form Frame Page",
        ["Zoom"] = "Form Frame Page",
        // members of Microsoft Forms' own designer.
        ["DesignMode"] = "Form Frame Page",
        ["GridX"] = "Form Frame Page",
        ["GridY"] = "Form Frame Page",
        ["InSelection"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["LayoutEffect"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox "
            + "MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["Object"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["OldHeight"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["OldLeft"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["OldTop"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["OldWidth"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["Select"] = "CheckBox ComboBox CommandButton Frame Image Label ListBox MultiPage OptionButton ScrollBar SpinButton TabStrip TextBox ToggleButton",
        ["Selected"] = "Form Frame Page",
        ["SetDefaultTabOrder"] = "Form Frame Page",
        ["ShowGridDots"] = "Form Frame Page",
        ["ShowToolbox"] = "Form Frame Page",
        ["SnapToGrid"] = "Form Frame Page",
        // looks that the control does not have.
        ["Appearance"] = "Frame",
        ["BackColor"] = "ScrollBar",
        ["BorderColor"] = "Frame",
        ["BordersSuppress"] = "CheckBox ComboBox ListBox OptionButton TextBox ToggleButton",
        ["BorderStyle"] = "Form Frame",
        ["DisplayStyle"] = "CheckBox ComboBox ListBox OptionButton TextBox ToggleButton",
        ["DropButtonStyle"] = "ComboBox TextBox",
        ["FontWeight"] = "CheckBox ComboBox CommandButton Label ListBox MultiPage OptionButton TabStrip TextBox ToggleButton",
        ["ForeColor"] = "ScrollBar",
        ["Picture"] = "Frame",
        ["PictureAlignment"] = "Form Frame Image Page",
        ["PicturePosition"] = "CheckBox OptionButton",
        ["PictureSizeMode"] = "Form Frame Page",
        ["PictureTiling"] = "Form Frame Image Page",
        ["ProportionalThumb"] = "ScrollBar",
        ["RightToLeft"] = "CommandButton Form Frame PictureBox ScrollBar TextBox",
        ["SelectionMargin"] = "ComboBox TextBox",
        ["ShowDropButtonWhen"] = "ComboBox TextBox",
        ["SpecialEffect"] = "ToggleButton",
        ["ToolTipText"] = "ScrollBar",
        ["TransitionEffect"] = "Page",
        ["TransitionPeriod"] = "Page",
        // how text is typed and selected.
        ["AutoWordSelect"] = "ComboBox TextBox",
        ["CurLine"] = "TextBox",
        ["CurTargetX"] = "ComboBox TextBox",
        ["CurTargetY"] = "ComboBox TextBox",
        ["CurX"] = "ComboBox TextBox",
        ["CurY"] = "TextBox",
        ["EnterFieldBehavior"] = "ComboBox TextBox",
        ["HideSelection"] = "ComboBox TextBox",
        ["IMEMode"] = "ComboBox ListBox TextBox",
        ["IntegralHeight"] = "TextBox",
        // members of other controls, which the class has from the libraries its description comes from.
        ["AddItem"] = "CheckBox CommandButton DirListBox DriveListBox FileListBox Frame Image Label Line OptionButton ScrollBar Shape TextBox Timer",
        ["Clear"] = "CheckBox CommandButton DirListBox DriveListBox FileListBox Frame Image Label Line OptionButton ScrollBar Shape TextBox Timer",
        ["Delay"] = "ScrollBar",
        ["GroupName"] = "CheckBox ToggleButton",
        ["MultiSelect"] = "CheckBox OptionButton ToggleButton",
        ["RemoveItem"] = "CheckBox CommandButton DirListBox DriveListBox FileListBox Frame Image Label Line OptionButton ScrollBar Shape TextBox Timer",
        ["SetFocus"] = "Frame Image Label",
        ["TabIndex"] = "Image",
        ["TabStop"] = "Frame Image Label",
        ["TopIndex"] = "DirListBox DriveListBox FileListBox",
        ["TripleState"] = "OptionButton",
        ["Valid"] = "CheckBox ComboBox ListBox OptionButton TextBox ToggleButton",
        // a data object that a program makes, which the clipboard's object is not.
        ["GetFromClipboard"] = "DataObject",
        ["PutInClipboard"] = "DataObject",
        ["StartDrag"] = "DataObject",
        // the designer's own members of a collection of controls.
        ["AlignToGrid"] = "Controls",
        ["BringForward"] = "Controls",
        ["BringToFront"] = "Controls",
        ["Enum"] = "Controls",
        ["Move"] = "Controls",
        ["SelectAll"] = "Controls",
        ["SendBackward"] = "Controls",
        ["SendToBack"] = "Controls",
    };
}
