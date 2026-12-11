using AiConfig.Core.Library;
using AiConfig.Core.Targets;
using Xunit;

namespace AiConfig.Tests;

public class LibraryTests
{
    private const string Skill = """
        ---
        name: sql-debug
        description: 'Popravi SQL napake: uporabi ko poizvedba pade.'
        ---

        # SQL debug

        Koraki …
        """;

    private static (TempDir T, string Home, string Proj) Setup()
    {
        var t = new TempDir();
        var home = Path.Combine(t.Path, "home");
        var proj = Path.Combine(t.Path, "proj");
        t.Write("home/.claude/skills/sql-debug/SKILL.md", Skill);
        t.Write("home/.claude/skills/sql-debug/references/primer.sql", "SELECT 1");
        t.Write("home/.claude/skills/synced/guid/x.txt", "upravlja Claude");
        t.Write("home/.claude/agents/reviewer.md", "---\nname: reviewer\ndescription: Pregled kode.\ntools:\n  - Read\n  - Grep\nmodel: sonnet\n---\nSi pregledovalec.\n");
        t.Write("proj/skills/sample-skill/SKILL.md", "---\nname: sample-skill\ndescription: Arhitektura.\n---\n# A\n");
        t.Write("proj/ai-system/skills/erp_logic.md", "# ERP logika\n\nStatusni tokovi dokumentov.\n");
        t.Write("proj/skills/sql-debug/SKILL.md", Skill.Replace("Koraki", "Drugačni koraki"));
        return (t, home, proj);
    }

    [Fact]
    public void Frontmatter_parses_quotes_lists_and_block_scalars()
    {
        var fm = Frontmatter.Parse("---\nname: a\ndescription: >\n  vrstica ena\n  vrstica dve\ntools: Read, Grep\nlist:\n  - x\n  - 'y z'\n---\nTelo\n");
        Assert.True(fm.Present);
        Assert.Null(fm.Error);
        Assert.Equal("vrstica ena vrstica dve", fm.Get("description"));
        Assert.Equal(["Read", "Grep"], fm.GetList("tools"));
        Assert.Equal(["x", "y z"], fm.GetList("list"));
        Assert.Equal("Telo\n", fm.Body);
        Assert.Equal("'a: b'", Frontmatter.Quote("a: b"));
        Assert.Equal("Popravi SQL napake: uporabi ko poizvedba pade.", Frontmatter.Parse(Skill).Get("description"));
    }

    [Fact]
    public void Scan_finds_locations_skips_managed_folders_and_flags_differences()
    {
        var (t, home, proj) = Setup();
        using var _ = t;
        var locs = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        Assert.Contains(locs, l => l.Id == "local" && !l.Exists);        // cilj, še ne obstaja
        Assert.DoesNotContain(locs, l => l.Id == "lib-agents-skills");   // knjižnice samo, če obstajajo

        var global = LibraryCatalog.Scan(locs.Single(l => l.Id == "global"));
        var s = Assert.Single(global); // "synced" brez SKILL.md je preskočen
        Assert.Equal("sql-debug", s.Name);
        Assert.Empty(s.Issues);
        Assert.Equal([Path.Combine("references", "primer.sql")], s.ExtraFiles);

        var other = LibraryCatalog.Scan(locs.Single(l => l.Id == "lib-skills")).Single(i => i.Name == "sql-debug");
        Assert.NotEqual(s.Hash, other.Hash);

        var erp = Assert.Single(LibraryCatalog.Scan(locs.Single(l => l.Id == "lib-ai-system")));
        Assert.Empty(erp.Issues); // knjižnica .md brez frontmatterja ni napaka
        Assert.False(locs.Single(l => l.Id == "lib-ai-system").Writable);
    }

    [Fact]
    public void Validation_rules()
    {
        Assert.Empty(LibraryCatalog.Validate(LibraryKind.Skill, Skill, "sql-debug"));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Skill, Skill, "drugo"), i => i.Contains("ne ujema"));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Skill, "---\nname: Velike\n---\nx", "Velike"), i => i.Contains("male črke"));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Skill, "---\nname: a\n---\nx", "a"), i => i.Contains("description"));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Skill, "brez", "a"), i => i.Contains("frontmatter"));
        Assert.Contains(LibraryCatalog.Validate(LibraryKind.Agent, "---\nname: a\ndescription: d\nmodel: gpt-4\n---\nx", "a"), i => i.Contains("model"));
        Assert.Empty(LibraryCatalog.Validate(LibraryKind.Agent, "---\nname: a\ndescription: d\nmodel: claude-opus-5-5\n---\nx", "a"));
        Assert.Empty(LibraryCatalog.Validate(LibraryKind.Skill, LibraryCatalog.Template(LibraryKind.Skill, "nov-skill"), "nov-skill"));
        Assert.Empty(LibraryCatalog.Validate(LibraryKind.Agent, LibraryCatalog.Template(LibraryKind.Agent, "nov-agent"), "nov-agent"));
    }

    [Fact]
    public void Install_copy_folder_with_extra_files_and_rename()
    {
        var (t, home, proj) = Setup();
        using var _ = t;
        var locs = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        var src = LibraryCatalog.Scan(locs.Single(l => l.Id == "global"))[0];
        var local = locs.Single(l => l.Id == "local");

        var plan = LibraryOps.PlanInstall(src, local, "sql-debug-2", InstallMode.Copy);
        Assert.Contains(plan.Preview.Warnings, w => w.Contains("sql-debug-2"));
        plan.Commit(new BackupStore(Path.Combine(t.Path, "_b")));

        var copied = Assert.Single(LibraryCatalog.Scan(local));
        Assert.Equal("sql-debug-2", copied.Name);
        Assert.Empty(copied.Issues);
        Assert.Equal("SELECT 1", File.ReadAllText(Path.Combine(copied.Folder!, "references", "primer.sql")));
    }

    [Fact]
    public void Install_flat_without_frontmatter_into_folder_adds_frontmatter()
    {
        var (t, home, proj) = Setup();
        using var _ = t;
        var locs = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        var erp = LibraryCatalog.Scan(locs.Single(l => l.Id == "lib-ai-system"))[0];
        var plan = LibraryOps.PlanInstall(erp, locs.Single(l => l.Id == "global"), "erp-logic", InstallMode.Copy);
        Assert.Contains(plan.Preview.Warnings, w => w.Contains("nima frontmatterja"));
        plan.Commit(new BackupStore(Path.Combine(t.Path, "_b")));
        var item = LibraryCatalog.Scan(locs.Single(l => l.Id == "global")).Single(i => i.Name == "erp-logic");
        Assert.Equal("Statusni tokovi dokumentov.", item.Description);
        Assert.Empty(item.Issues);
    }

    [Fact]
    public void Install_overwrite_backs_up_folder_and_restore_works()
    {
        var (t, home, proj) = Setup();
        using var _ = t;
        var locs = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        var other = LibraryCatalog.Scan(locs.Single(l => l.Id == "lib-skills")).Single(i => i.Name == "sql-debug");
        var global = locs.Single(l => l.Id == "global");
        var store = new BackupStore(Path.Combine(t.Path, "_b"));

        var plan = LibraryOps.PlanInstall(other, global, "sql-debug", InstallMode.Copy);
        Assert.Contains(plan.Preview.Warnings, w => w.Contains("že obstaja"));
        var res = plan.Commit(store);
        Assert.EndsWith(".zip", res.BackupPath);
        var now = LibraryCatalog.Scan(global)[0];
        Assert.Contains("Drugačni koraki", File.ReadAllText(now.FilePath));
        Assert.Empty(now.ExtraFiles); // cela mapa zamenjana

        store.Restore(store.List().First(e => e.BackupPath == res.BackupPath));
        var restored = LibraryCatalog.Scan(global)[0];
        Assert.DoesNotContain("Drugačni", File.ReadAllText(restored.FilePath));
        Assert.Single(restored.ExtraFiles);
    }

    [Fact]
    public void Link_creates_junction_and_remove_keeps_original()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (t, home, proj) = Setup();
        using var _ = t;
        var locs = LibraryCatalog.Locations(LibraryKind.Skill, proj, home);
        var repo = LibraryCatalog.Scan(locs.Single(l => l.Id == "lib-skills"))[0];
        var global = locs.Single(l => l.Id == "global");
        var store = new BackupStore(Path.Combine(t.Path, "_b"));

        LibraryOps.PlanInstall(repo, global, "sample-skill", InstallMode.Link).Commit(store);
        var linked = LibraryCatalog.Scan(global).Single(i => i.Name == "sample-skill");
        Assert.True(linked.IsLink);
        Assert.Throws<InvalidOperationException>(() => LibraryOps.PlanEdit(linked, "x"));
        Assert.Throws<InvalidOperationException>(() => LibraryOps.PlanInstall(repo, global, "sample-skill", InstallMode.Link));

        var rm = LibraryOps.PlanRemove(linked);
        Assert.Contains(rm.Preview.Warnings, w => w.Contains("samo povezava"));
        rm.Commit(store);
        Assert.DoesNotContain(LibraryCatalog.Scan(global), i => i.Name == "sample-skill");
        Assert.True(File.Exists(repo.FilePath)); // izvirnik ostane
    }

    [Fact]
    public void Edit_create_remove_agent_and_library_is_readonly()
    {
        var (t, home, proj) = Setup();
        using var _ = t;
        var store = new BackupStore(Path.Combine(t.Path, "_b"));
        var locs = LibraryCatalog.Locations(LibraryKind.Agent, proj, home);
        var global = locs.Single(l => l.Id == "global");
        var agent = LibraryCatalog.Scan(global)[0];
        Assert.Equal(["Read", "Grep"], agent.Meta!.GetList("tools"));

        var edit = LibraryOps.PlanEdit(agent, File.ReadAllText(agent.FilePath).Replace("sonnet", "opus"));
        Assert.Contains("+ model: opus", edit.Preview.MaskedDiff);
        Assert.NotNull(edit.Commit(store).BackupPath);

        var local = locs.Single(l => l.Id == "local");
        LibraryOps.PlanCreate(local, "nov-agent", LibraryCatalog.Template(LibraryKind.Agent, "nov-agent")).Commit(store);
        Assert.Throws<InvalidOperationException>(() => LibraryOps.PlanCreate(local, "nov-agent", "x"));
        Assert.Throws<InvalidOperationException>(() => LibraryOps.PlanCreate(local, "Slabo Ime", "x"));

        var created = Assert.Single(LibraryCatalog.Scan(local));
        LibraryOps.PlanRemove(created).Commit(store);
        Assert.Empty(LibraryCatalog.Scan(local));
        Assert.Contains(store.List(), e => e.OriginalPath == Path.GetFullPath(created.FilePath));

        var lib = LibraryCatalog.Scan(LibraryCatalog.Locations(LibraryKind.Skill, proj, home).Single(l => l.Id == "lib-skills"))[0];
        Assert.Throws<InvalidOperationException>(() => LibraryOps.PlanRemove(lib));
    }
}
