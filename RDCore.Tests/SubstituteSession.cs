using NSubstitute;
using RDCore.SDK.Runtime;
using RDCore.SDK.Runtime.Abstract.Execution;

namespace RDCore.Tests;

/// <summary>
/// A substitute for a runtime session, in the default environment: the environment's profile is a record, which a substitute does not make of its own.
/// </summary>
internal static class SubstituteSession
{
    /// <summary>
    /// A new substitute session whose environment is <see cref="RuntimeEnvironmentProfile.Default"/>.
    /// </summary>
    public static IRuntimeSession Create()
    {
        var session = Substitute.For<IRuntimeSession>();
        session.Environment.Returns(RuntimeEnvironmentProfile.Default);
        return session;
    }
}
