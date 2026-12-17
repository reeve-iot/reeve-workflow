using System.Globalization;
using ReeveWorkflow.Machine.Tests.Support;

if (args.Length > 0)
{
    var culture = CultureInfo.GetCultureInfo(args[0]);
    CultureInfo.CurrentCulture = culture;
    CultureInfo.DefaultThreadCurrentCulture = culture;
}

Console.Out.Write(MachineFixtures.FixedProgram().Fingerprint);
