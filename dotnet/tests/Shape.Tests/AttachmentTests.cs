using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Shape;
using Shape.Attributes;
using Shape.Auth;
using Shape.Core;
using Shape.Pdf;
using Shape.Upload;
using Xunit;

namespace Shape.Tests;

[Entity("cases", Writable = true)]
[Access(Roles = new[] { "user", "admin" })]
public sealed class AttCase
{
    [Id][AutoIncrement] public int Id { get; set; }
    public int OwnerId { get; set; }
    [Column(Length = 50)] public string Title { get; set; } = "";
}

[Entity("case_files", Writable = true)]
[Access(Roles = new[] { "user", "admin" })]
public sealed class AttCaseFile
{
    [Id][AutoIncrement] public int Id { get; set; }
    public int CaseId { get; set; }
    public int OwnerId { get; set; }
    [Column(Length = 64)] public string FileKey { get; set; } = "";
    [Column(Length = 255)] public string Filename { get; set; } = "";
    [Column(Length = 100)] public string MimeType { get; set; } = "";
    public long SizeBytes { get; set; }
    [Column(Length = 64)] public string Sha256 { get; set; } = "";
}

[Entity("issues", Writable = true)]
[Access(Roles = new[] { "user", "admin" })]
public sealed class LgIssue
{
    [Id][AutoIncrement] public int Id { get; set; }
    public int OwnerId { get; set; }
    [Column(Length = 50)] public string Title { get; set; } = "";
}

[Entity("issue_attachments", Writable = true)]
[Access(Roles = new[] { "user", "admin" })]
public sealed class LgAttachment
{
    [Id][AutoIncrement] public int Id { get; set; }
    public int IssueId { get; set; }
    public int OwnerId { get; set; }
    [Column(Length = 255)] public string FileName { get; set; } = "";
    [Column(Length = 100)] public string? MimeType { get; set; }
    public long SizeBytes { get; set; }
    [Column(Length = 30)] public string PostedAt { get; set; } = "";
    [Column(Length = 500)] public string? StoragePath { get; set; }
    [Column(Length = 64)] public string? Sha256 { get; set; }
}

/// <summary>Private attachments — mirror of the PHP Attachments.phpt.</summary>
public sealed class AttachmentTests : IDisposable
{
    private static readonly Dictionary<string, ScopeConfig> Scopes = new(StringComparer.Ordinal)
    {
        ["owner_id"] = new ScopeConfig { Self = true, UnscopedRoles = new() { "admin" } }
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shape-att-{Guid.NewGuid():N}");
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"shape-att-{Guid.NewGuid():N}.db");
    private readonly Database _db;
    private readonly AttachmentService _svc;
    private readonly BatchExecutor _executor;
    private readonly DocumentService _docs;

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n");

    public AttachmentTests()
    {
        Directory.CreateDirectory(_dir);
        var dbConfig = new DatabaseConfig { Driver = "sqlite", ConnectionString = $"Data Source={_dbFile}" };
        _db = new Database(dbConfig);
        _db.Exec("CREATE TABLE cases (id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INTEGER NOT NULL, title TEXT NOT NULL)", new());
        _db.Exec("CREATE TABLE case_files (id INTEGER PRIMARY KEY AUTOINCREMENT, case_id INTEGER NOT NULL, owner_id INTEGER NOT NULL, " +
                 "file_key TEXT NOT NULL, filename TEXT NOT NULL, mime_type TEXT NOT NULL, size_bytes INTEGER NOT NULL, sha256 TEXT NOT NULL)", new());
        _db.Exec("INSERT INTO cases (owner_id, title) VALUES (1, 'mine'), (2, 'theirs')", new());

        var config = ShapeApp.FromTypes(new[] { typeof(AttCase), typeof(AttCaseFile) }, new ShapeConfig
        {
            Db = dbConfig,
            Scopes = Scopes,
            Access = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["cases"] = new() { "user", "admin" },
                ["case_files"] = new() { "user", "admin" }
            }
        });
        var executor = _executor = new BatchExecutor(_db, new MaskRegistry(config.Masks), new ValidatorRegistry(), null, Scopes);
        var uploads = new UploadManager(new()
        {
            ["case_files"] = new UploadEntry
            {
                Storage = new() { Driver = "local", Path = _dir },
                Roles = new() { "user", "admin" },
                MaxSize = 1024 * 1024,
                MimeTypes = new() { "application/pdf" },
                Attachments = new AttachmentsConfig
                {
                    Table = "case_files",
                    Fields = new() { "case_id" },
                    Parents = new() { ["case_id"] = "cases" }
                }
            }
        });
        _svc = new AttachmentService(uploads, executor);
        _docs = new DocumentService(executor, new()
        {
            ["case_sheet"] = new()
            {
                ["mask"] = "cases.get", ["params"] = new List<object?> { "id" }, ["filename"] = "case-{id}.pdf",
                ["blocks"] = new List<object?> { new Dictionary<string, object?> { ["type"] = "heading", ["text"] = "Case {title}" } },
                ["archive"] = new Dictionary<string, object?>
                {
                    ["upload"] = "case_files",
                    ["fields"] = new Dictionary<string, object?> { ["case_id"] = "{id}" }
                }
            },
            ["plain_sheet"] = new()
            {
                ["mask"] = "cases.get", ["params"] = new List<object?> { "id" },
                ["blocks"] = new List<object?> { new Dictionary<string, object?> { ["type"] = "heading", ["text"] = "x" } }
            }
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        try { File.Delete(_dbFile); } catch { }
    }

    private static Dictionary<string, object?> Ctx(string role, int? userId) =>
        new() { ["id"] = userId ?? 9, ["role"] = role, ["user_id"] = userId, ["owner_id"] = userId };

    private static FormFileCollection Files(string name, byte[] bytes)
    {
        var col = new FormFileCollection();
        col.Add(new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/pdf"
        });
        return col;
    }

    private static Dictionary<string, string> Form(string? caseId) =>
        caseId == null ? new() : new() { ["case_id"] = caseId };

    private int StoredCount() => Directory.GetFiles(_dir, "*.pdf").Length;

    private static string Code(Action a)
    {
        try { a(); } catch (ApiException e) { return e.ApiCode; }
        return "(none)";
    }

    private static async Task<string> CodeAsync(Func<Task> a)
    {
        try { await a(); } catch (ApiException e) { return e.ApiCode; }
        return "(none)";
    }

    [Fact]
    public async Task Parent_access_callback_can_be_stricter_than_parent_visibility()
    {
        _db.Exec("INSERT INTO cases (owner_id, title) VALUES (1, 'viewonly'), (1, 'hidden')", new());   // ids 3, 4
        var calls = new List<string>();
        var guarded = new AttachmentService(new UploadManager(new()
        {
            ["case_files"] = new UploadEntry
            {
                Storage = new() { Driver = "local", Path = _dir }, Roles = new() { "user", "admin" }, MaxSize = 1024 * 1024, MimeTypes = new() { "application/pdf" },
                Attachments = new AttachmentsConfig
                {
                    Table = "case_files", Fields = new() { "case_id" }, Parents = new() { ["case_id"] = "cases" },
                    Access = (action, parents, auth, attachment) =>
                    {
                        var title = (string)parents["case_id"]["title"]!;
                        calls.Add(action + ":" + title);
                        return !((title == "viewonly" && action != "read") || (title == "hidden" && action == "read"));
                    }
                }
            }
        }), _executor);
        var u1 = Ctx("user", 1);
        Assert.Equal("AUTH_FORBIDDEN", await CodeAsync(() => guarded.UploadAsync("case_files", Files("x.pdf", Pdf), Form("3"), u1)));   // visible, read-only
        Assert.Equal(0, StoredCount());                                                                                               // nothing stored
        var ok = await guarded.UploadAsync("case_files", Files("x.pdf", Pdf), Form("1"), u1);
        Assert.Equal(new[] { "write:viewonly", "write:mine" }, calls.ToArray());
        var ro = await _svc.UploadAsync("case_files", Files("ro.pdf", Pdf), Form("3"), u1);
        var hid = await _svc.UploadAsync("case_files", Files("hid.pdf", Pdf), Form("4"), u1);
        guarded.Open("case_files", Convert.ToInt64(ro["id"]), u1).Stream.Dispose();                                                  // read allowed
        Assert.Equal("AUTH_FORBIDDEN", Code(() => guarded.Delete("case_files", Convert.ToInt64(ro["id"]), u1)));                     // delete not
        Assert.Equal("NOT_FOUND", Code(() => guarded.Open("case_files", Convert.ToInt64(hid["id"]), u1)));                           // refused read = missing
        Assert.Equal("NOT_FOUND", await CodeAsync(() => guarded.UploadAsync("case_files", Files("x.pdf", Pdf), Form("2"), u1)));     // invisible parent wins
        guarded.Delete("case_files", Convert.ToInt64(ok["id"]), u1);
        _svc.Delete("case_files", Convert.ToInt64(ro["id"]), u1);
        _svc.Delete("case_files", Convert.ToInt64(hid["id"]), u1);
        Assert.Equal(0, StoredCount());
    }

    [Fact]
    public async Task File_name_rules_refuse_double_extensions_and_mismatching_content_and_hooks_fire()
    {
        var events = new List<string>();
        var strict = new AttachmentService(new UploadManager(new()
        {
            ["case_files"] = new UploadEntry
            {
                Storage = new() { Driver = "local", Path = _dir }, Roles = new() { "user", "admin" }, MaxSize = 1024 * 1024,
                AllowedExtensions = new() { "pdf", "png", "ZIP" }, DeniedExtensions = new() { "svg" }, MaxSizeByExtension = new() { ["png"] = 20 },
                Attachments = new AttachmentsConfig
                {
                    Table = "case_files", Fields = new() { "case_id" }, Parents = new() { ["case_id"] = "cases" },
                    OnAttached = e => events.Add($"attached|{e.Attachment["filename"]}|{e.Attachment["case_id"]}|{e.Parents["case_id"]["title"]}|{e.Auth["id"]}"),
                    OnDeleted = e => { events.Add($"deleted|{e.Attachment["filename"]}|{e.Attachment["id"]}|{e.Upload}"); throw new InvalidOperationException("hook failure is not fatal"); }
                }
            }
        }), _executor);
        var u1 = Ctx("user", 1);
        Task<string> Bad(string name, byte[]? bytes = null) => CodeAsync(() => strict.UploadAsync("case_files", Files(name, bytes ?? Pdf), Form("1"), u1));
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("run.exe"));                        // not in the allowlist
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("noextension"));
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("x.php.pdf"));                      // double extension
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("x.pdf.php"));
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("x.svg.pdf"));                      // denied in any position
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("x.PHP.PDF"));                      // case-insensitive
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("x.png"));                          // PDF content under a .png name (and over its 20-byte limit)
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await Bad("picture.pdf", Encoding.ASCII.GetBytes("just text\n")));
        Assert.Equal(0, StoredCount());                                                       // every refusal left nothing behind
        Assert.Empty(events);
        var ok = await strict.UploadAsync("case_files", Files("Report.v2.FINAL.PDF", Pdf), Form("1"), u1);
        Assert.Equal(new[] { "attached|Report.v2.FINAL.PDF|1|mine|1" }, events.ToArray());
        strict.Delete("case_files", Convert.ToInt64(ok["id"]), u1);                           // the throwing hook does not undo the delete
        Assert.Equal($"deleted|Report.v2.FINAL.PDF|{ok["id"]}|case_files", events[1]);
        Assert.Equal("NOT_FOUND", Code(() => strict.Open("case_files", Convert.ToInt64(ok["id"]), u1)));
        Assert.Equal(0, StoredCount());
        // no extension option: unchanged for existing apps (x.php.pdf accepted, the stored key never uses the client name)
        var legacy = await _svc.UploadAsync("case_files", Files("x.php.pdf", Pdf), Form("1"), u1);
        _svc.Delete("case_files", Convert.ToInt64(legacy["id"]), u1);
    }

    [Fact]
    public async Task Existing_table_with_other_column_names_and_old_file_keys_works_through_columns_and_defaults()
    {
        var ldir = Path.Combine(Path.GetTempPath(), $"shape-att-legacy-{Guid.NewGuid():N}");
        var lfile = Path.Combine(Path.GetTempPath(), $"shape-att-legacy-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(ldir);
        try
        {
            var dbConfig = new DatabaseConfig { Driver = "sqlite", ConnectionString = $"Data Source={lfile}" };
            using var ldb = new Database(dbConfig);
            ldb.Exec("CREATE TABLE issues (id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INTEGER NOT NULL, title TEXT NOT NULL)", new());
            ldb.Exec("CREATE TABLE issue_attachments (id INTEGER PRIMARY KEY AUTOINCREMENT, issue_id INTEGER NOT NULL, owner_id INTEGER NOT NULL, " +
                     "file_name TEXT NOT NULL, mime_type TEXT NULL, size_bytes INTEGER NOT NULL DEFAULT 0, posted_at TEXT NOT NULL, storage_path TEXT NULL, sha256 TEXT NULL)", new());
            ldb.Exec("INSERT INTO issues (owner_id, title) VALUES (1, 'mine')", new());
            var oldKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();   // 32 hex, no extension: the tracker's historical format
            File.WriteAllText(Path.Combine(ldir, oldKey), "legacy bytes");
            ldb.Exec("INSERT INTO issue_attachments (issue_id, owner_id, file_name, mime_type, size_bytes, posted_at, storage_path, sha256) VALUES " +
                     "(1, 1, 'old.txt', 'text/plain', 12, '2025-01-01 00:00:00', @k, NULL), (1, 1, 'imported.doc', NULL, 5, '2025-01-01 00:00:00', NULL, NULL)", new() { ["k"] = oldKey });
            var cfg = ShapeApp.FromTypes(new[] { typeof(LgIssue), typeof(LgAttachment) }, new ShapeConfig
            {
                Db = dbConfig, Scopes = Scopes,
                Access = new Dictionary<string, List<string>>(StringComparer.Ordinal) { ["issues"] = new() { "user", "admin" }, ["issue_attachments"] = new() { "user", "admin" } }
            });
            var exec = new BatchExecutor(ldb, new MaskRegistry(cfg.Masks), new ValidatorRegistry(), null, Scopes);
            var svc = new AttachmentService(new UploadManager(new()
            {
                ["issue_files"] = new UploadEntry
                {
                    Storage = new() { Driver = "local", Path = ldir }, Roles = new() { "user", "admin" }, MaxSize = 1024 * 1024,
                    Attachments = new AttachmentsConfig
                    {
                        Table = "issue_attachments", Fields = new() { "issue_id" }, Parents = new() { ["issue_id"] = "issues" },
                        Columns = new() { ["file_key"] = "storage_path", ["filename"] = "file_name" },
                        Defaults = new() { ["posted_at"] = new Func<Dictionary<string, object?>, Dictionary<string, Dictionary<string, object?>>, object?>((a, p) => "2026-12-20 10:00:00") }
                    }
                }
            }), exec);
            var u1 = Ctx("user", 1);
            var o = svc.Open("issue_files", 1L, u1);                                            // an old file under its old key is served
            using (o.Stream)
            {
                using var ms = new MemoryStream();
                o.Stream.CopyTo(ms);
                Assert.Equal("legacy bytes", Encoding.ASCII.GetString(ms.ToArray()));
                Assert.Equal("old.txt", o.Filename);
            }
            Assert.Equal("NOT_FOUND", Code(() => svc.Open("issue_files", 2L, u1)));             // metadata-only row: 404, not an error
            Assert.Equal("NOT_FOUND", Code(() => svc.Open("issue_files", 1L, Ctx("user", 2))));  // scopes still apply
            var n = await svc.UploadAsync("issue_files", Files("new.pdf", Pdf), new Dictionary<string, string> { ["issue_id"] = "1" }, u1);
            var row = ldb.Run("SELECT file_name, storage_path, posted_at, size_bytes FROM issue_attachments WHERE id = @id", new() { ["id"] = n["id"] }).Rows[0];
            Assert.Equal("new.pdf", Convert.ToString(row[0]));
            Assert.True(File.Exists(Path.Combine(ldir, Convert.ToString(row[1])!)));
            Assert.Equal("2026-12-20 10:00:00", Convert.ToString(row[2]));
            Assert.Equal(Pdf.Length, Convert.ToInt32(row[3]));
            svc.Delete("issue_files", Convert.ToInt64(n["id"]), u1);
            svc.Delete("issue_files", 2L, u1);                                                  // deleting a row without a file works
            Assert.True(File.Exists(Path.Combine(ldir, oldKey)));                               // the old file is untouched
            var bad = new AttachmentService(new UploadManager(new()
            {
                ["x"] = new UploadEntry { Storage = new() { Driver = "local", Path = ldir }, Attachments = new AttachmentsConfig { Table = "issue_attachments", Columns = new() { ["sha256"] = "a;b" } } }
            }), exec);
            Assert.Equal("UPLOAD_CONFIG_ERROR", Code(() => bad.Delete("x", 1L, u1)));            // column names are validated
        }
        finally
        {
            try { Directory.Delete(ldir, true); } catch { }
            try { File.Delete(lfile); } catch { }
        }
    }

    [Fact]
    public async Task Upload_creates_row_without_url_and_owner_reads_bytes_back()
    {
        var r = await _svc.UploadAsync("case_files", Files("../../etc/passwd\".pdf", Pdf), Form("1"), Ctx("user", 1));
        Assert.NotNull(r["id"]);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Pdf)).ToLowerInvariant(), r["sha256"]);
        Assert.Equal("application/pdf", r["mime_type"]);
        Assert.False(r.ContainsKey("url"));
        var fn = (string)r["filename"]!;
        Assert.DoesNotContain('/', fn);
        Assert.DoesNotContain('"', fn);
        Assert.Equal(1, StoredCount());

        var id = Convert.ToInt64(r["id"]);
        using (var o = _svc.Open("case_files", id, Ctx("user", 1)).Stream)
        {
            using var ms = new MemoryStream();
            o.CopyTo(ms);
            Assert.Equal(Pdf, ms.ToArray());
        }
        _svc.Open("case_files", id, Ctx("admin", null)).Stream.Dispose(); // admin sees everything
    }

    [Fact]
    public async Task Other_user_gets_NOT_FOUND_for_open_and_delete_and_missing_is_the_same()
    {
        var id = Convert.ToInt64((await _svc.UploadAsync("case_files", Files("a.pdf", Pdf), Form("1"), Ctx("user", 1)))["id"]);
        Assert.Equal("NOT_FOUND", Code(() => _svc.Open("case_files", id, Ctx("user", 2))));
        Assert.Equal("NOT_FOUND", Code(() => _svc.Delete("case_files", id, Ctx("user", 2))));
        Assert.Equal("NOT_FOUND", Code(() => _svc.Open("case_files", 9999L, Ctx("user", 1))));
    }

    [Fact]
    public async Task Upload_to_someone_elses_case_is_refused_before_anything_is_stored()
    {
        Assert.Equal("NOT_FOUND", await CodeAsync(() => _svc.UploadAsync("case_files", Files("x.pdf", Pdf), Form("2"), Ctx("user", 1))));
        Assert.Equal(0, StoredCount());
    }

    [Fact]
    public async Task Missing_parent_wrong_mime_and_oversize_are_rejected_with_nothing_left_on_disk()
    {
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await CodeAsync(() => _svc.UploadAsync("case_files", Files("x.pdf", Pdf), Form(null), Ctx("user", 1))));
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await CodeAsync(() => _svc.UploadAsync("case_files", Files("x.pdf", Encoding.ASCII.GetBytes("just text\n")), Form("1"), Ctx("user", 1))));
        var big = new byte[Pdf.Length + 1024 * 1024];
        Pdf.CopyTo(big, 0);
        Assert.Equal("UPLOAD_VALIDATION_ERROR", await CodeAsync(() => _svc.UploadAsync("case_files", Files("big.pdf", big), Form("1"), Ctx("user", 1))));
        Assert.Equal(0, StoredCount());
    }

    [Fact]
    public async Task Anonymous_caller_is_rejected_by_endpoint_roles()
    {
        var id = Convert.ToInt64((await _svc.UploadAsync("case_files", Files("a.pdf", Pdf), Form("1"), Ctx("user", 1)))["id"]);
        Assert.Equal("AUTH_FORBIDDEN", Code(() => _svc.Open("case_files", id, new())));
    }

    [Fact]
    public async Task Delete_removes_row_and_file()
    {
        var id = Convert.ToInt64((await _svc.UploadAsync("case_files", Files("a.pdf", Pdf), Form("1"), Ctx("user", 1)))["id"]);
        _svc.Delete("case_files", id, Ctx("user", 1));
        Assert.Equal("NOT_FOUND", Code(() => _svc.Open("case_files", id, Ctx("user", 1))));
        Assert.Equal(0, StoredCount());
    }

    [Fact]
    public void Entry_without_attachments_is_not_an_attachment_entry()
    {
        var plain = new AttachmentService(new UploadManager(new() { ["covers"] = new UploadEntry { Storage = new() { Path = _dir } } }),
            new BatchExecutor(_db, new MaskRegistry(new()), new ValidatorRegistry()));
        Assert.False(plain.IsAttachmentEntry("covers"));
    }

    [Fact]
    public async Task Archive_stores_the_generated_pdf_as_attachment()
    {
        var q = new Dictionary<string, string?> { ["id"] = "1" };
        var a = await _docs.ArchiveAsync("case_sheet", q, Ctx("user", 1), _svc, "20261126120000Z");
        Assert.Equal("case-1.pdf", a["filename"]);
        Assert.Equal("application/pdf", a["mime_type"]);
        Assert.Equal(1L, Convert.ToInt64(a["case_id"]));
        Assert.Equal(1, StoredCount());

        var id = Convert.ToInt64(a["id"]);
        var opened = _svc.Open("case_files", id, Ctx("user", 1));
        using var ms = new MemoryStream();
        await using (var st = opened.Stream) await st.CopyToAsync(ms);
        var bytes = ms.ToArray();
        Assert.Equal("%PDF-1.4", Encoding.ASCII.GetString(bytes, 0, 8));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), a["sha256"]);
        Assert.Equal((long)bytes.Length, Convert.ToInt64(a["size"]));

        // the archived copy follows the case's scope
        Assert.Equal("NOT_FOUND", Code(() => _svc.Open("case_files", id, Ctx("user", 2))));

        // every call stores a NEW copy
        var a2 = await _docs.ArchiveAsync("case_sheet", q, Ctx("user", 1), _svc, "20261126130000Z");
        Assert.NotEqual(a["id"], a2["id"]);
        Assert.Equal(2, StoredCount());
    }

    [Fact]
    public async Task Archive_refuses_what_the_caller_cannot_see_and_stores_nothing()
    {
        var q = new Dictionary<string, string?> { ["id"] = "2" };   // someone else's case
        Assert.Equal("NOT_FOUND", await CodeAsync(() => _docs.ArchiveAsync("case_sheet", q, Ctx("user", 1), _svc)));
        Assert.Equal("NOT_FOUND", await CodeAsync(() => _docs.ArchiveAsync("plain_sheet", new Dictionary<string, string?> { ["id"] = "1" }, Ctx("user", 1), _svc)));
        Assert.Equal("NOT_FOUND", await CodeAsync(() => _docs.ArchiveAsync("nope", q, Ctx("user", 1), _svc)));
        Assert.NotEqual("(none)", await CodeAsync(() => _docs.ArchiveAsync("case_sheet", new Dictionary<string, string?> { ["id"] = "1" }, new(), _svc)));
        Assert.Equal(0, StoredCount());
    }
}
