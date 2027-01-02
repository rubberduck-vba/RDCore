using RDCore.External.Automation;
using RDCore.Forms.Avalonia.Rendering;
using RDCore.Forms.Import.VB6;
using RDCore.Forms.Model;
using RDCore.Forms.Xaml;
using RDCore.SDK.Runtime;
using RDCore.SDK.Workspace.Forms;
using Model = RDCore.Forms.Model;

namespace RDCore.External.Forms.RDForms;

/// <summary>
/// Hosts RDForms forms and Visual Basic 6.0 forms in RDForms windows: each form's model is read from its RDForms document, or from its designer's text and its
/// <c>.frx</c>, and is an object of an <see cref="RDFormsAutomationServer"/>.
/// </summary>
/// <remarks>
/// The window raises the events of the form and of its controls through the server's sinks. A user's close does not close it: the form's sink is asked to
/// (<see cref="FormWindowEvents.Close"/>), and the program unloads the form, or does not.
/// </remarks>
/// <param name="server">The server the forms are objects of.</param>
public sealed class RDFormsFormHost(RDFormsAutomationServer server) : IFormHost
{
    private const int ClassNotRegistered = unchecked((int)0x80040154);
    private const int Failed = unchecked((int)0x80004005);
    private const int MemberNotFound = unchecked((int)0x80020003);

    // whether this host's program runs, which holds the windows' messages.
    private readonly object _holdGate = new();
    private bool _holding;

    // whether a form was made since a DoEvents last found none: what its window posted waits for the next one, after it is destroyed too.
    private volatile bool _hadForms;

    // the program's App.KeepSystemTheme, which each window is given as it is made. Written on the UI thread once it is started.
    private volatile bool _keepSystemTheme;

    // the program's App.Title, which the windows' application is named with. Written on the UI thread once it is started.
    private volatile string _applicationName = string.Empty;

    /// <summary>
    /// The server the forms are objects of.
    /// </summary>
    public RDFormsAutomationServer Server { get; } = server;

    /// <summary>
    /// Whether a form is one of this host's.
    /// </summary>
    /// <param name="form">The handle of the form.</param>
    public bool Owns(object form) => Server.Owns(form);

    /// <inheritdoc/>
    public bool IsAvailable => true;

    /// <inheritdoc/>
    public bool HostsVisualBasic6Forms => true;

    // before the UI thread is started there is no window to give it to, and it is not started for this: the first form's window is given it as it is made.
    // Once it is, the value and every window's change together on that thread, so that a form made meanwhile is never given the one before.
    /// <inheritdoc/>
    public bool KeepSystemTheme
    {
        get => _keepSystemTheme;
        set
        {
            if (!RDFormsUI.IsStarted)
            {
                _keepSystemTheme = value;
                return;
            }

            RDFormsUI.Run(Server.Program, () =>
            {
                _keepSystemTheme = value;
                foreach (var hosted in Server.Forms)
                {
                    hosted.Window.KeepSystemTheme = value;
                }
            });
        }
    }

    // before the UI thread is started there is no application to name, and it is not started for this: its first start names it. Once it is, the
    // application is renamed on that thread.
    /// <inheritdoc/>
    public string ApplicationName
    {
        get => _applicationName;
        set
        {
            if (!RDFormsUI.IsStarted)
            {
                _applicationName = value;
                return;
            }

            RDFormsUI.Run(Server.Program, () =>
            {
                _applicationName = value;
                RDFormsUI.ApplicationName = value;
            });
        }
    }

    // the forms made next are given it: a program's settings are told before its first form is made, and stay.
    /// <inheritdoc/>
    public RegionalSettings RegionalSettings
    {
        get => Server.Regional;
        set => Server.Regional = value;
    }

    /// <inheritdoc/>
    public ScreenSize GetScreenSize(bool unattended)
    {
        StartWindows(unattended);
        var size = RDFormsUI.Run(Server.Program, RDFormsScreen.Primary);
        return new(size.Width, size.Height);
    }

    /// <inheritdoc/>
    public bool ClipboardHasText(bool unattended) => OnClipboard(unattended, RDFormsClipboard.HasText);

    /// <inheritdoc/>
    public string? GetClipboardText(bool unattended) => OnClipboard(unattended, RDFormsClipboard.GetText);

    /// <inheritdoc/>
    public void SetClipboardText(string? text, bool unattended) => _ = OnClipboard(unattended, () =>
    {
        if (text is null)
        {
            RDFormsClipboard.Clear();
        }
        else
        {
            RDFormsClipboard.SetText(text);
        }

        return true;
    });

    // the headless platform's clipboard is one in memory. An unattended program is refused where the process's windows are the desktop's already, rather than
    // given what the person copied.
    private T OnClipboard<T>(bool unattended, Func<T> use)
    {
        RDFormsUI.Start(unattended ? RDFormsPlatform.Headless : Server.Platform, _applicationName);
        return RDFormsUI.Run(Server.Program, () => RDFormsUI.KeepEvents(() =>
        {
            try
            {
                return use();
            }
            catch (TimeoutException busy)
            {
                throw new AutomationException(IFormHost.ClipboardBusy, busy.Message);
            }
        }));
    }

    // an unattended program's windows are where no screen is needed, and never the desktop's: the process's windows would be the desktop's for good.
    private void StartWindows(bool unattended)
    {
        if (unattended)
        {
            RDFormsUI.StartUnattended(_applicationName);
        }
        else
        {
            RDFormsUI.Start(Server.Platform, _applicationName);
        }
    }

    /// <inheritdoc/>
    public object Create(FormDefinition form)
    {
        if (form.Kind is not (FormDesignerKind.VisualBasic6 or FormDesignerKind.RDForms))
        {
            throw new AutomationException(ClassNotRegistered, $"{form.Name}: RDForms hosts RDForms forms and Visual Basic 6.0 forms only.");
        }

        var model = ModelOf(form);
        var root = model.Root;
        StartWindows(form.Unattended);

        return RDFormsUI.Run(Server.Program, () =>
        {
            // a VB6 form's code reads a control's position and size in its container's scale (twips in a Frame), and the form's own, its window's, in twips; an
            // RDForms form's code reads them in pixels.
            var visualBasic = form.Kind == FormDesignerKind.VisualBasic6;
            var hosted = new RDFormsForm(model, visualBasic ? CodeUnit.VB6 : CodeUnit.Pixel, Server.Program, Server.LetCoercion)
            {
                IsVisualBasic = visualBasic,
                IsUnattended = form.Unattended,
            };
            // in the program's theme before anything shows it.
            hosted.Window.KeepSystemTheme = _keepSystemTheme;
            // a VB6 form whose StartUpPosition is Manual opens where its file says, as in VB6: its window is there from its load.
            if (visualBasic && root.Get(Properties.StartUpPosition) == StartUpPosition.Manual && root.IsSet(Properties.Left) && root.IsSet(Properties.Top))
            {
                foreach (var place in new[] { Properties.Left, Properties.Top })
                {
                    hosted.Window.SetExtent(place, hosted.Window.ExtentOf(place, hosted.Unit), hosted.Unit);
                }
            }

            Server.Forms.Add(hosted);
            _hadForms = true;
            return hosted.Handle;
        });
    }

    // the form's model: the one its designer's text declares (an RDForms form's document, or a VB6 form's designer block, read in place), or, with no
    // text, an empty form with the caption its designer gives it.
    private static Model.FormDefinition ModelOf(FormDefinition form)
    {
        if (form.DesignerText is not { } text)
        {
            // a VB6 form is in twips, and a form is VB6's by what reads its file.
            var empty = form.Kind == FormDesignerKind.VisualBasic6
                ? VB6FormReader.Read($"VERSION 5.00\r\nBegin VB.Form {form.Name} \r\nEnd\r\n").Form!
                : new Model.FormDefinition(new ComponentInstance(ComponentClasses.Form, form.Name));
            empty.Root.Set(Properties.Caption, form.Caption ?? form.Name);
            return empty;
        }

        Model.FormDefinition? model;
        if (form.Kind == FormDesignerKind.RDForms)
        {
            // what is wrong with a picture was said by whoever opened it: the form is made without the ones it was not given.
            var read = FormXaml.Read(text, (string path, out string? problem) =>
            {
                problem = null;
                return form.Pictures.FirstOrDefault(picture => picture.Path == path)?.Content;
            });
            model = read.Form ?? throw new AutomationException(Failed,
                $"{form.Name}: its document cannot be read. {string.Join(" ", read.Diagnostics.Where(d => d.Severity == FormXamlSeverity.Error))}");
        }
        else
        {
            var options = new VB6ImportOptions { Encoding = SDK.Runtime.CodePageEncoding.Of(form.AnsiCodePage) };
            var import = VB6FormReader.Read(text, form.State.IsEmpty ? null : form.State.ToArray(), options);
            model = import.Form ?? throw new AutomationException(Failed,
                $"{form.Name}: its designer cannot be read. {string.Join(" ", import.Diagnostics.Where(d => d.Severity == VB6ImportSeverity.Error))}");
        }

        if (!ReferenceEquals(model.Root.Class, ComponentClasses.Form))
        {
            throw new AutomationException(ClassNotRegistered, $"{form.Name}: RDForms cannot host a {model.Root.Class.TypeName} yet.");
        }

        return model;
    }

    /// <inheritdoc/>
    public void Show(object form, bool modal, object? owner = null)
    {
        var hosted = FormOf(form);
        var owning = owner is null ? null : FormOf(owner);
        RDFormsUI.Run(Server.Program, () =>
        {
            RDFormsAutomationServer.Alive(hosted.Handle);
            if (modal)
            {
                hosted.ShowModal(Server.Forms.Where(other => !ReferenceEquals(other, hosted)), owning);
            }
            else
            {
                hosted.Show(owning);
            }
        });
    }

    /// <inheritdoc/>
    public void Hide(object form)
    {
        var hosted = FormOf(form);
        RDFormsUI.Run(Server.Program, () =>
        {
            RDFormsAutomationServer.Alive(hosted.Handle);
            hosted.Hide();
        });
    }

    /// <inheritdoc/>
    public bool IsShown(object form)
    {
        var hosted = FormOf(form);
        return RDFormsUI.Run(Server.Program, () =>
        {
            RDFormsAutomationServer.Alive(hosted.Handle);
            return hosted.Window.IsVisible;
        });
    }

    /// <inheritdoc/>
    public string GetCaption(object form)
    {
        var hosted = FormOf(form);
        return RDFormsUI.Run(Server.Program, () =>
        {
            RDFormsAutomationServer.Alive(hosted.Handle);
            return hosted.Model.Root.Get(Properties.Caption);
        });
    }

    /// <inheritdoc/>
    public void SetCaption(object form, string caption)
    {
        var hosted = FormOf(form);
        RDFormsUI.Run(Server.Program, () =>
        {
            RDFormsAutomationServer.Alive(hosted.Handle);
            hosted.Model.Root.Set(Properties.Caption, caption);
        });
    }

    // a Visual Basic 6.0 form's position and size are members of its own object model, which its server serves: only a UserForm's are its form host's,
    // and RDForms hosts no UserForm.
    /// <inheritdoc/>
    public FormBounds GetBounds(object form)
    {
        var hosted = FormOf(form);
        RDFormsUI.Run(Server.Program, () => RDFormsAutomationServer.Alive(hosted.Handle));
        throw new AutomationException(MemberNotFound, "RDForms hosts Visual Basic 6.0 forms only: a form's Left, Top, Width and Height are its own members.");
    }

    /// <inheritdoc/>
    public void SetBounds(object form, FormBounds bounds)
    {
        var hosted = FormOf(form);
        RDFormsUI.Run(Server.Program, () => RDFormsAutomationServer.Alive(hosted.Handle));
        throw new AutomationException(MemberNotFound, "RDForms hosts Visual Basic 6.0 forms only: a form's Left, Top, Width and Height are its own members.");
    }

    /// <inheritdoc/>
    public void Leave(object form)
    {
        var hosted = FormOf(form);
        RDFormsUI.Run(Server.Program, () =>
        {
            RDFormsAutomationServer.Alive(hosted.Handle);
            hosted.Hide();
        });
    }

    /// <inheritdoc/>
    public void Destroy(object form)
    {
        if (form is RDFormsObject { IsForm: true } handle)
        {
            Server.Destroy(handle.Form);
        }
    }

    /// <inheritdoc/>
    public void Hold(bool running)
    {
        lock (_holdGate)
        {
            if (running != _holding)
            {
                _holding = running;
                RDFormsUI.Hold(running);
            }
        }
    }

    /// <inheritdoc/>
    public void DoEvents()
    {
        if (_hadForms)
        {
            RDFormsUI.Run(Server.Program, () =>
            {
                _hadForms = Server.Forms.Count > 0;
                RDFormsUI.Pump();
            });
        }
    }

    private static RDFormsForm FormOf(object form)
        => form is RDFormsObject { IsForm: true } handle ? handle.Form : throw new AutomationException(unchecked((int)0x80020005), "The object is not a form of RDForms.");
}
