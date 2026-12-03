using System.Text.Json;
using System.Xml.Linq;

namespace SqlXmlAnalyzer.UiTests;

public sealed record NativeExpected(string LongSql, string LongObject, string DiagnosticTitle, string EvidenceLabel,
    string[] Victims, int LargeProcesses, int LargeResources);

public static class NativeFixtures
{
    // Authoring only: explicit synthetic input facts, no analyzer or UI output consulted.
    public static void Prepare(string repository, string destination)
    {
        if (Directory.Exists(destination)) throw new IOException("Native fixture destination must be new");
        Directory.CreateDirectory(destination);
        foreach (string name in new[] { "imp13_overlapping_deadlock.xdl", "deadlock_multiple_events.xdl", "imp10_scoped_identities.sqlplan", "imp20_navigation_branches.sqlplan", "small_plan_six_left_joins.sqlplan" })
            File.Copy(Path.Combine(repository, "SqlXmlAnalyzer.Tests", "TestData", name), Path.Combine(destination, name));
        var expected = new NativeExpected("SELECT " + new string('x', 24000) + "\n-- tail", "database.schema." + new string('n', 1500),
            "Range Lock（范围锁证据）", "owner.mode", ["a", "c"], 81, 80);
        var document = SafeXmlHelper.ParseSafe(File.ReadAllText(Path.Combine(destination, "imp13_overlapping_deadlock.xdl")));
        var a = document.Root!.Element("process-list")!.Elements("process").Single(p => (string?)p.Attribute("id") == "a");
        a.Element("inputbuf")!.Value = expected.LongSql;
        document.Root.Element("process-list")!.Elements("process").Single(p => (string?)p.Attribute("id") == "b").Element("inputbuf")!.Remove();
        document.Root.Element("resource-list")!.Elements("keylock").Single(p => (string?)p.Attribute("id") == "key-ac").SetAttributeValue("objectname", expected.LongObject);
        WriteXml("long-missing.xdl", document);
        var noVictim = SafeXmlHelper.ParseSafe(File.ReadAllText(Path.Combine(destination, "imp13_overlapping_deadlock.xdl")));
        noVictim.Root!.Element("victim-list")!.RemoveNodes(); WriteXml("no-victim.xdl", noVictim);
        var large = new XDocument(new XComment("Synthetic UI workload; not production deadlock chronology"), new XElement("deadlock",
            new XElement("victim-list", new XElement("victimProcess", new XAttribute("id", "p0"))),
            new XElement("process-list", Enumerable.Range(0, 81).Select(i => new XElement("process", new XAttribute("id", "p" + i), new XAttribute("spid", 100 + i), new XAttribute("ecid", "0"), new XElement("inputbuf", "SELECT synthetic")))),
            new XElement("resource-list", Enumerable.Range(0, 80).Select(i => new XElement("keylock", new XAttribute("id", "r" + i), new XAttribute("objectname", "synthetic.T" + i),
                new XElement("owner-list", new XElement("owner", new XAttribute("id", "p" + (i + 1)), new XAttribute("mode", "X"))),
                new XElement("waiter-list", new XElement("waiter", new XAttribute("id", "p" + i), new XAttribute("mode", "S"))))))));
        WriteXml("large.xdl", large);
        var cancel = new XDocument(large);
        cancel.Root!.Element("process-list")!.ReplaceNodes(Enumerable.Range(0, 10000).Select(i =>
            new XElement("process", new XAttribute("id", "p" + i), new XAttribute("spid", 100 + i), new XAttribute("ecid", "0"))));
        WriteXml("cancel-workload.xdl", cancel);
        File.WriteAllText(Path.Combine(destination, "empty.xdl"), "");
        File.WriteAllText(Path.Combine(destination, "malformed.xdl"), "<deadlock><process-list>");
        File.WriteAllText(Path.Combine(destination, "partial.xdl"), "<events><event name='xml_deadlock_report'><data name='xml_report'><value><deadlock><victim-list/><process-list><process id='partial-a' spid='51'/></process-list><resource-list/></deadlock></value></data></event><event name='xml_deadlock_report'><data name='xml_report'><value>invalid payload</value></data></event></events>");
        EvidenceBundle.AtomicJson(Path.Combine(destination, "native-expected.json"), expected);
        var files = Directory.GetFiles(destination).Order(StringComparer.Ordinal).Select(file => new { path = Path.GetFileName(file), sha256 = EvidenceBundle.Hash(file) }).ToArray();
        EvidenceBundle.AtomicJson(Path.Combine(destination, "fixtures.json"), new { Synthetic = true, Derivation = "Existing checked-in literal XML plus explicit authoring constants; no analyzer/UI generated expected", fixtures = files });
        void WriteXml(string name, XDocument xml) => File.WriteAllText(Path.Combine(destination, name), xml.ToString(SaveOptions.DisableFormatting));
    }
}
