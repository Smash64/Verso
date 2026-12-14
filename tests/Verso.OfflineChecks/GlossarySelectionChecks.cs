using Verso.Core;

internal static class GlossarySelectionChecks
{
    public static void Run()
    {
        var candidates = Enumerable.Range(0,6500).Select(i=>new PreparedEntry("名称","Reference"+i,"书目","","")).ToList();
        var corpus = string.Join(" ",candidates.Select(e=>e.Source));
        candidates.AddRange([
            new("名称","Il","他","主语","",Essential:true),
            new("术语","discipline","规训","",""),
            new("术语","épistémè","知识型","核心概念","",Essential:true),
            new("名称","Absent","虚构","核心","",Essential:true),
            new("短语","never again","不再","",""),
            new("短语","passing thought","偶尔想到","",""),
            new("名称","Foucault","福柯","","",["傅柯"])
        ]);
        var a = corpus+" Il Il Il discipline épistémè never again never again passing thought Foucault";
        var b = "Il discipline never again passing thought";
        var selected = GlossarySelection.Choose(candidates,
            [new("a","a",[new("p1",a,[a])]), new("b","b",[new("p2",b,[b])])],default);
        if (!selected.SetEquals(["discipline","épistémè","never again","Foucault"]))
            throw new Exception("Glossary selection: " + string.Join(",",selected.Take(10)));
        var revision = new GlossaryRevision([new("Alice","Al","Alice"),new("Alice","Alice","Alice"),
            new("Bob","Al","Bob"),new("Alice","Mary","Alice"),new("Maria","Mary","Mary")], strict:true);
        var paragraph = new BookParagraph("p","Alice Maria",["Alice Maria"]);
        var saved = new SavedParagraph("p",["Al Mary Alps."],true,"manual",DateTimeOffset.UtcNow);
        var changed = revision.Apply(paragraph,saved);
        if (changed == null || changed.TextRuns.Single() != "Alice Mary Alps." || revision.Apply(paragraph,changed)!=null ||
            revision.Apply(new("p","Alice Bob Maria",["Alice Bob Maria"]),saved)!=null ||
            revision.Apply(new("p","Nora",["Nora"]),saved)!=null ||
            revision.Apply(paragraph,saved with { Origin = "keep-source" })!=null)
            throw new Exception("Strict glossary application is not safe");
        Console.WriteLine("Glossary checks passed: 6507 synthetic candidates, protected forms, ambiguity, scope and repeat clicks.");
    }
}
