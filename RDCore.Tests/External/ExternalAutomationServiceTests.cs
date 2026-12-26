using RDCore.External.Automation;
using RDCore.External.Hosting;
using RDCore.External.Protocol;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace RDCore.Tests.External;

/// <summary>
/// The external host answers its environment host's requests with the servers of its platform: objects cross as handles, a failure as what the server reported, and
/// an event goes to the environment host while the thread that raised it waits - making, meanwhile, the calls its handlers make.
/// </summary>
[TestClass]
[TestCategory("External host")]
public sealed class ExternalAutomationServiceTests
{
    private sealed class Valve
    {
        public Action<AutomationEvent>? Raise { get; set; }

        public Valve? Twin { get; set; }

        public int Thread => Environment.CurrentManagedThreadId;

        public void Fill(ref int amount) => amount *= 2;

        // raises an event inside the call, as a server does for what can be cancelled, and says whether it was.
        public string Tap(int amount)
        {
            var arguments = new object?[] { amount, false };
            Raise?.Invoke(new AutomationEvent("Spilled", arguments, isSynchronous: true, _ => { }));
            return $"{amount} cancelled={arguments[1]}";
        }

        public void Break() => throw new AutomationException(unchecked((int)0x800A03EC), "The valve is broken.", "Rig");
    }

    private sealed class FakePlatform : IAutomationServer
    {
        public List<object> Released { get; } = [];

        // the one object that is a picture, and what it pictures.
        public (object Target, SessionPicture Content)? Pictured { get; set; }

        public SessionPicture? PictureOf(object target) => Pictured is { } pictured && ReferenceEquals(pictured.Target, target) ? pictured.Content : null;

        public List<SessionObjectReference> Changed { get; } = [];

        public void SessionObjectChanged(SessionObjectReference changed) => Changed.Add(changed);

        public bool IsAvailable => true;

        public Valve? LastCreated { get; private set; }

        public object CreateObject(string progId) => progId == "Rig.Valve"
            ? LastCreated = new Valve()
            : throw new AutomationException(unchecked((int)0x800401F3), "Invalid class string.");

        public object? Invoke(object target, string member, AutomationInvocation invocation, object?[] arguments, bool[] byReference, CultureInfo culture)
        {
            var flags = BindingFlags.Public | BindingFlags.Instance | invocation switch
            {
                AutomationInvocation.Get => BindingFlags.GetProperty,
                AutomationInvocation.Let => BindingFlags.SetProperty,
                _ => BindingFlags.InvokeMethod,
            };
            try
            {
                return target.GetType().InvokeMember(member, flags, null, target, arguments, CultureInfo.InvariantCulture);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is AutomationException failure)
            {
                throw failure;
            }
        }

        public string? ClassNameOf(object target) => target is Valve ? "Rig.Valve" : null;

        public bool MoveNext(object enumerator, out object? current)
        {
            current = null;
            return false;
        }

        public void Reset(object enumerator)
        {
        }

        public void Advise(object source, IAutomationEventSink sink) => ((Valve)source).Raise = sink.OnEvent;

        public void Unadvise(object source) => ((Valve)source).Raise = null;

        // what each release waits for first.
        public Action<object> Releasing { get; init; } = _ => { };

        public void Release(object handle)
        {
            Releasing(handle);
            Released.Add(handle);
        }
    }

    private static long Create(ExternalAutomationService service)
        => service.Create(new AutomationCreateParams { ProgId = "Rig.Valve" }).Handle;

    private static AutomationInvokeResult Invoke(ExternalAutomationService service, long target, string member, params ExternalValue[] arguments)
        => service.Invoke(new AutomationInvokeParams
        {
            Target = target,
            Member = member,
            Invocation = AutomationInvocation.Method,
            Arguments = arguments,
            ByReference = new bool[arguments.Length],
            Culture = string.Empty,
        });

    private static ExternalValue Wire(object? value) => ExternalValues.ToWire(value, _ => 0);

    [TestMethod]
    public void APictureOfTheServers_CrossesWithItsBytes_AndAnyOtherObjectAsNone()
    {
        var platform = new FakePlatform();
        var service = new ExternalAutomationService(platform);
        var pictured = Create(service);
        platform.Pictured = (platform.LastCreated!, new SessionPicture([1, 2, 3], 16, 32, IsNew: false));
        var other = Create(service);

        var picture = service.Picture(new AutomationPictureParams { Target = pictured });
        var none = service.Picture(new AutomationPictureParams { Target = other });

        Assert.IsNull(picture.Failure);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, picture.Picture!.Bytes);
        Assert.AreEqual((16, 32), (picture.Picture.Width, picture.Picture.Height));
        Assert.IsNull(none.Failure);
        Assert.IsNull(none.Picture);
    }

    [TestMethod]
    public void AnObjectTheServerHandsOverTwice_IsOneHandle()
    {
        var service = new ExternalAutomationService(new FakePlatform());
        var valve = Create(service);

        // the twin of the valve's twin is the valve itself.
        var twin = Create(service);
        _ = service.Invoke(new AutomationInvokeParams
        {
            Target = valve, Member = "Twin", Invocation = AutomationInvocation.Let, Arguments = [new ExternalValue { Kind = ExternalValueKind.Object, Handle = twin }],
            ByReference = [false], Culture = string.Empty,
        });
        var first = service.Invoke(new AutomationInvokeParams { Target = valve, Member = "Twin", Invocation = AutomationInvocation.Get, Culture = string.Empty });
        var second = service.Invoke(new AutomationInvokeParams { Target = valve, Member = "Twin", Invocation = AutomationInvocation.Get, Culture = string.Empty });

        Assert.AreEqual(ExternalValueKind.Object, first.Returned.Kind);
        Assert.AreEqual(twin, first.Returned.Handle);
        Assert.AreEqual(first.Returned.Handle, second.Returned.Handle);
    }

    [TestMethod]
    public void AnArgumentPassedByReference_IsWhatTheServerWroteToIt_AndNoOtherIsSaid()
    {
        var service = new ExternalAutomationService(new FakePlatform());
        var valve = Create(service);

        var filled = service.Invoke(new AutomationInvokeParams
        {
            Target = valve, Member = "Fill", Invocation = AutomationInvocation.Method, Arguments = [Wire(21)], ByReference = [true], Culture = string.Empty,
        });

        Assert.AreEqual("42", filled.Arguments.Single().Text);
    }

    [TestMethod]
    public void WhatTheServerReported_IsTheFailure_WithItsCodeItsMessageAndItsSource()
    {
        var service = new ExternalAutomationService(new FakePlatform());

        var broken = Invoke(service, Create(service), "Break");
        var unknown = service.Create(new AutomationCreateParams { ProgId = "Rig.Nothing" });

        Assert.AreEqual(unchecked((int)0x800A03EC), broken.Failure!.HResult);
        Assert.AreEqual("The valve is broken.", broken.Failure.Message);
        Assert.AreEqual("Rig", broken.Failure.Source);
        Assert.AreEqual(unchecked((int)0x800401F3), unknown.Failure!.HResult);
    }

    [TestMethod]
    public void AnObjectThatWasLetGoOf_IsLetGoOfByTheServer_AndIsNoLongerThere()
    {
        var platform = new FakePlatform();
        var service = new ExternalAutomationService(platform);
        var valve = Create(service);

        _ = service.Release(new AutomationReleaseParams { Handle = valve });
        var after = Invoke(service, valve, "Break");

        Assert.HasCount(1, platform.Released);
        Assert.AreEqual(unchecked((int)0x80010108), after.Failure!.HResult);
    }

    [TestMethod]
    public void AnEventThatACallRaises_IsAnsweredByTheEnvironmentHost_AndTheCallsItsHandlersMake_AreMadeOnTheThreadThatRaisedIt()
    {
        var service = new ExternalAutomationService(new FakePlatform());
        var valve = Create(service);
        _ = service.Advise(new AutomationAdviseParams { Source = valve });

        int? madeOn = null;
        AutomationEventParams? told = null;
        service.RaiseOnClient = raised => Task.Run(() =>
        {
            // a handler that asks the server something, from wherever the environment host runs it.
            told = raised;
            var asked = service.Invoke(new AutomationInvokeParams
            {
                Target = valve, Member = "Thread", Invocation = AutomationInvocation.Get, Culture = string.Empty, HandlingEvent = raised.Event,
            });
            madeOn = int.Parse(asked.Returned.Text!, CultureInfo.InvariantCulture);
            return new AutomationEventResult { Arguments = [raised.Arguments[0], Wire(true)] };
        });

        var tapped = Invoke(service, valve, "Tap", Wire(5));

        Assert.AreEqual("5 cancelled=True", tapped.Returned.Text);
        Assert.AreEqual("Spilled", told!.Name);
        Assert.IsTrue(told.IsSynchronous);
        Assert.AreEqual(Environment.CurrentManagedThreadId, madeOn);
    }

    // raises an event with the arguments, which the environment host answers as `answer` does, and gives them back as the server finds them.
    private static object?[] Raise(object?[] arguments, Func<ExternalAutomationService, ExternalValue[], AutomationEventResult> answer)
    {
        var platform = new FakePlatform();
        var service = new ExternalAutomationService(platform);
        _ = service.Advise(new AutomationAdviseParams { Source = Create(service) });
        service.RaiseOnClient = raised => Task.FromResult(answer(service, raised.Arguments));

        platform.LastCreated!.Raise!(new AutomationEvent("Offered", arguments, isSynchronous: true, _ => { }));
        return arguments;
    }

    private static void LetGo(ExternalAutomationService service, ExternalValue passed)
        => Assert.IsNull(service.Release(new AutomationReleaseParams { Handle = passed.Handle }).Failure);

    // Excel's WorkbookBeforeSave(ByVal Wb, ByVal SaveAsUI, Cancel): the session lets go of a Wb no handler kept before it answers.
    [TestMethod]
    [DataRow(true, DisplayName = "an object no handler keeps")]
    [DataRow(false, DisplayName = "an object a handler keeps")]
    public void WhatTheHandlersLeft_IsWhatTheServerFinds_AfterAnObjectTheEventPassed(bool isLetGo)
    {
        var book = new Valve();

        var found = Raise([book, false, false], (service, passed) =>
        {
            if (isLetGo)
            {
                LetGo(service, passed[0]);
            }

            return new AutomationEventResult { Arguments = [passed[0], Wire(true), Wire(true)] };
        });

        CollectionAssert.AreEqual(new object[] { book, true, true }, found);
    }

    // ADO's WillChangeField(ByVal cFields, ByVal Fields, adStatus, ByVal pRecordset) passes its fields in an array.
    [TestMethod]
    public void WhatTheHandlersLeft_IsWhatTheServerFinds_AfterAnArrayOfObjectsNoHandlerKeeps()
    {
        var field = new Valve();

        var found = Raise([new[] { new UnknownWrapper(field) }, false], (service, passed) =>
        {
            LetGo(service, passed[0].Elements!.Single());
            return new AutomationEventResult { Arguments = [passed[0], Wire(true)] };
        });

        Assert.AreSame(field, ((UnknownWrapper[])found[0]!).Single().WrappedObject);
        Assert.AreEqual(true, found[1]);
    }

    [TestMethod]
    public void AnObjectTheEventPassed_LeftInAnotherArgument_IsTheOneTheServerFindsThere()
    {
        var other = new Valve();

        var found = Raise([new Valve(), other, false], (service, passed) =>
        {
            LetGo(service, passed[0]);
            LetGo(service, passed[1]);
            return new AutomationEventResult { Arguments = [passed[1], passed[1], Wire(true)] };
        });

        CollectionAssert.AreEqual(new object[] { other, other, true }, found);
    }

    [TestMethod]
    public void AnObjectTheEventDidNotPass_LeftInAnArgument_IsTheOneTheServerFindsThere()
    {
        var own = new Valve();

        var found = Raise([own, false], (service, _) => new AutomationEventResult
        {
            Arguments = [new ExternalValue { Kind = ExternalValueKind.Object, Handle = Create(service) }, Wire(true)],
        });

        Assert.IsInstanceOfType<Valve>(found[0]);
        Assert.AreNotSame(own, found[0]);
        Assert.AreEqual(true, found[1]);
    }

    [TestMethod]
    public void AnEventThatFailed_LeavesTheServerItsArguments()
    {
        var book = new Valve();

        var found = Raise([book, false], (_, passed) => new AutomationEventResult
        {
            Arguments = [passed[0], Wire(true)], Failure = new ExternalFailure { HResult = unchecked((int)0x80004005), Message = "The handler failed." },
        });

        CollectionAssert.AreEqual(new object[] { book, false }, found);
    }

    // what reads no answer at all is a fault of the platform's, and is not kept from the server's side.
    [TestMethod]
    public void AnAnswerThatIsNoValue_IsAFailure_AndIsNotHidden()
        => Assert.ThrowsExactly<FormatException>(() => Raise([new Valve(), false], (_, passed) => new AutomationEventResult
        {
            Arguments = [passed[0], new ExternalValue { Kind = ExternalValueKind.Boolean, Text = "neither" }],
        }));

    [TestMethod]
    public void EveryObjectStillHeld_IsLetGoOf_WhenTheHostEnds_ThoughOneOfTheirServersIsGone()
    {
        var gone = false;
        var platform = new FakePlatform
        {
            Releasing = _ =>
            {
                if (gone)
                {
                    gone = false;
                    throw new AutomationException(unchecked((int)0x800706BA), "The server is not available.");
                }
            },
        };
        var service = new ExternalAutomationService(platform);
        _ = Create(service);
        _ = Create(service);
        var released = Create(service);
        _ = Create(service);
        _ = service.Release(new AutomationReleaseParams { Handle = released });
        gone = true;

        service.ReleaseAll(Timeout.InfiniteTimeSpan);

        // four, less the one that was let go of already and the one whose server is gone.
        Assert.HasCount(3, platform.Released);
        Assert.HasCount(3, platform.Released.Distinct(ReferenceEqualityComparer.Instance));
    }

    // a server that never answers: the host stops waiting for it.
    [TestMethod]
    [Timeout(60_000)]
    public void AServerThatDoesNotAnswer_DoesNotKeepTheHostFromEnding()
    {
        using var never = new ManualResetEventSlim();
        var platform = new FakePlatform { Releasing = _ => never.Wait() };
        var service = new ExternalAutomationService(platform);
        _ = Create(service);

        service.ReleaseAll(TimeSpan.Zero);

        Assert.IsEmpty(platform.Released);
        never.Set();
    }

    [TestMethod]
    public void AnEventNobodyListensTo_IsNotRaised_AndTheServerFindsItsArgumentsAsItPassedThem()
    {
        var service = new ExternalAutomationService(new FakePlatform());
        var valve = Create(service);
        _ = service.Advise(new AutomationAdviseParams { Source = valve });
        _ = service.Unadvise(new AutomationUnadviseParams { Source = valve });
        service.RaiseOnClient = _ => throw new AssertFailedException("an event of an object nobody listens to was raised");

        Assert.AreEqual("6 cancelled=False", Invoke(service, valve, "Tap", Wire(6)).Returned.Text);
    }

    [TestMethod]
    public void AChangeOfAnObjectOfTheSessions_ReachesThePlatformsServer_WithWhatItHolds_AsAStandInOfTheSessions()
    {
        var platform = new FakePlatform();
        var service = new ExternalAutomationService(platform);
        var font = new SessionFont("Arial", IsNamed: true, 12m, 700, 0, Italic: true, Underline: false, Strikethrough: false);

        SessionReleaseParams? released = null;
        service.ReleaseOnClient = told =>
        {
            released = told;
            return Task.FromResult(new ExternalDoneResult());
        };

        var done = service.SessionChanged(new SessionChangedParams { SessionObject = "font 3", Font = font });
        var changed = Assert.ContainsSingle(platform.Changed);
        changed.Host.Release(changed.SessionObject, 1);

        Assert.IsNull(done.Failure);
        Assert.AreEqual(("font 3", font), (changed.SessionObject, changed.Font));
        Assert.AreEqual(("font 3", 1), (released?.SessionObject, released?.Crossings), "the server's side lets go of it through the environment host");
    }
}
