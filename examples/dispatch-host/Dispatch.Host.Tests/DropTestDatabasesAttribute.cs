using System.Reflection;
using Xunit;
using Xunit.v3;

namespace Dispatch.Host.Tests;

[AttributeUsage(AttributeTargets.Class)]
public sealed class DropTestDatabasesAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest, IXunitTest test) => ClusterBackends.DropCreatedDatabases();
}
