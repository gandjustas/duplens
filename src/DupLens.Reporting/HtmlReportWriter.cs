using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DupLens.Core;

namespace DupLens.Reporting;

/// <summary>Self-contained HTML report (§11): inline CSS/JS, no CDN. Family list with side-by-side
/// member comparison, an original/normalized toggle, evidence bars, fan-in and refactor hint.
/// Original source is read from disk at report time (filePath + span); normalized view from Tokens.</summary>
public sealed class HtmlReportWriter : IReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Format => "html";

    public async Task WriteAsync(ScanResult result, string? outDir, CancellationToken ct)
    {
        var fileCache = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? ReadFile(string path)
        {
            if (fileCache.TryGetValue(path, out var cached)) return cached;
            string? text = null;
            try { text = File.ReadAllText(path); } catch { /* source unavailable */ }
            return fileCache[path] = text;
        }

        string Span(UnitInfo info)
        {
            var text = ReadFile(info.FilePath);
            if (text is null || info.StartOffset < 0 || info.EndOffset > text.Length || info.EndOffset <= info.StartOffset)
                return Strings.Html_NoSource;
            return text[info.StartOffset..info.EndOffset];
        }

        string Lines(FragmentPlace p)
        {
            var lines = ReadFile(p.Unit.Info.FilePath)?.ReplaceLineEndings("\n").Split('\n');
            if (lines is null || p.StartLine < 1 || p.EndLine > lines.Length || p.EndLine < p.StartLine) return Strings.Html_NoSource;
            var part = lines[(p.StartLine - 1)..p.EndLine];
            int indent = part.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
            return string.Join('\n', part.Select(l => l.Length >= indent ? l[indent..] : ""));
        }

        var families = result.Families.Select(f =>
        {
            // Display labels for edge endpoints / satellites / evidence pair (collision-aware).
            var endpoints = (f.Edges?.SelectMany(e => new[] { e.A, e.B }) ?? [])
                .Concat(f.Satellites ?? [])
                .Concat(f.EvidencePair is { } p ? [p.A, p.B] : [])
                .Distinct(StringComparer.Ordinal).ToList();
            var labels = MemberLabels.Format(endpoints, f.Members);
            var labelOf = endpoints.Zip(labels).ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);

            return new
            {
                kind = f.Kind.ToString(),
                kindLabel = CloneKindLabels.Of(f),
                priority = f.Priority,
                topic = f.Topic,
                fanIn = f.FanIn,
                logical = Baseline.IsLogical(f),
                group = NearCopy.IsRaised(f) ? nameof(NearCopy) : f.Kind.ToString(),
                review = f.Review.ToString(),
                hint = f.Hint,
                cost = ReportMessages.Cost(f),
                advice = ReportMessages.Advice(f),
                isMixed = f.IsMixed,
                refactorLocation = f.RefactorLocation,
                fingerprint = f.FamilyFingerprint.ToHex(),
                change = ReportMessages.Change(f.Change),
                blocks = result.BlocksAgainstBaseline(f),
                added = f.AddedMembers,
                isNew = f.IsNew,
                isTest = f.IsTest,
                evidence = f.Evidence,
                evidencePair = f.EvidencePair is { } ep ? new[] { labelOf[ep.A], labelOf[ep.B] } : null,
                satellites = f.Satellites?.Select(s => labelOf[s]).ToArray(),
                copySets = Baseline.IsLogical(f) && f.CopySets() is { Count: > 1 } sets
                    ? sets.Select(s => new
                    {
                        count = s.Members.Count,
                        names = MemberLabels.List([.. s.Members.Select(MemberId.Of)], f.Members),
                        literals = s.LiteralsDiffer,
                    }).ToArray()
                    : null,
                edges = f.Edges?.Select(e => new
                {
                    a = labelOf[e.A],
                    b = labelOf[e.B],
                    kind = e.Kind.ToString(),
                    kindLabel = CloneKindLabels.Of(e.Kind),
                    evidence = e.Evidence,
                    fragments = e.Fragments?.Select(fr => new
                    {
                        aStart = fr.StartLineA, aEnd = fr.EndLineA, bStart = fr.StartLineB, bEnd = fr.EndLineB,
                    }).ToArray(),
                }).ToArray(),
                members = f.Members.Take(8).Select(m => new
                {
                    file = ShortPath(m.Info.FilePath),
                    line = m.Info.StartLine,
                    owner = m.Info.OwnerType,
                    name = m.Info.Name,
                    project = m.Info.ProjectName,
                    original = Span(m.Info),
                    normalized = m.Tokens.IsDefaultOrEmpty ? "" : string.Join(" ", m.Tokens.Select(t => t.Text)),
                }).ToArray(),
                memberCount = f.Members.Count,
            };
        }).ToArray();

        var near = NearCopy.Groups(result.Families);
        var payload = new
        {
            tool = "DupLens",
            toolVersion = ToolInfo.Version,
            generatedAtUtc = DateTime.UtcNow,
            units = result.UnitsAnalyzed,
            files = result.FilesAnalyzed,
            projects = result.ProjectsAnalyzed,
            kinds = Enum.GetValues<CloneKind>().ToDictionary(k => k.ToString(), CloneKindLabels.Of, StringComparer.Ordinal),
            elapsedSeconds = Math.Round(result.Elapsed.TotalSeconds, 1),
            loader = result.LoaderUsed,
            semantic = ReportMessages.Semantic(result),
            informational = near.Take(1).Select(_ => new
            {
                kind = nameof(NearCopy), title = Strings.Near_Title, reason = Strings.Near_Reason,
                methods = near.Sum(g => g.Members.Count), fragments = 0,
            }).Concat(InformationalSummary.Of(result.Families).Select(g => new
            {
                kind = g.Kind.ToString(), title = CloneKindLabels.Of(g.Kind), reason = g.Reason, methods = g.Methods, fragments = g.WithFragment.Count,
            })),
            copies = ReportMessages.ExtendedCopies(result.ExtendedCopies) is not { } aboutCopies ? null : new
            {
                title = Strings.Copies_Title,
                about = aboutCopies,
                items = result.ExtendedCopies!.Select(c => new
                {
                    owners = c.Members.Select(m => m.Info.OwnerType).Distinct(StringComparer.Ordinal).Take(4), size = ReportMessages.ExtendedCopySize(c), count = c.Members.Count,
                    members = c.Members.Take(8).Select(m => new
                    {
                        file = ShortPath(m.Info.FilePath), line = $"{m.Info.StartLine}–{m.Info.EndLine}", owner = m.Info.OwnerType,
                        name = m.Info.Name, project = m.Info.ProjectName, original = Lines(new FragmentPlace(m, m.Info.StartLine, m.Info.EndLine)),
                    }),
                }),
            },
            fragments = ReportMessages.Fragments(result.Fragments) is not { } about ? null : new
            {
                title = Strings.Fragments_Title,
                about,
                items = result.Fragments!.Listed.Select(f => new
                {
                    owners = ReportMessages.FragmentOwners(f).Take(4), size = ReportMessages.FragmentSize(f), count = f.Places.Count,
                    members = f.Places.Take(8).Select(p => new
                    {
                        file = ShortPath(p.Unit.Info.FilePath), line = $"{p.StartLine}–{p.EndLine}", owner = p.Unit.Info.OwnerType,
                        name = p.Unit.Info.Name, project = p.Unit.Info.ProjectName, original = Lines(p),
                    }),
                }),
            },
            warnings = ReportMessages.Of(result),
            families,
        };
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string html = Localize(Template).Replace("__DATA__", json.Replace("<", "\\u003c", StringComparison.Ordinal));

        string dir = outDir ?? ".";
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "duplens-report.html");
        await File.WriteAllTextAsync(file, html, new UTF8Encoding(false), ct);
        await Console.Out.WriteLineAsync(Strings.Html_File.With(Path.GetFullPath(file)));
    }

    /// <summary>[[Name]] in the template is the text Html_Name. The texts stand inside HTML and script strings, so they have no quotes.</summary>
    private static string Localize(string template) =>
        Regex.Replace(template, @"\[\[(?<name>\w+)\]\]", m => Strings.ResourceManager.GetString("Html_" + m.Groups["name"].Value, CultureInfo.CurrentUICulture)
            ?? throw new InvalidOperationException(m.Value), RegexOptions.None, TimeSpan.FromSeconds(10));

    private static string ShortPath(string path) => PathUtil.Shorten(path);

    private const string Template = """
<!doctype html>
<html lang="[[Lang]]"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>[[Title]]</title>
<style>
:root{--bg:#f6f7f9;--card:#fff;--ink:#1f2937;--muted:#6b7280;--line:#e5e7eb;
--t1:#1d4ed8;--t2:#b45309;--t2p:#166534;--t3:#7c3aed;--shape:#64748b;--guard:#0891b2;--accent:#1d4ed8}
*{box-sizing:border-box}
body{font-family:system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;color:var(--ink);background:var(--bg);margin:0;padding:20px;line-height:1.45}
.wrap{max-width:1180px;margin:0 auto}
h1{font-size:1.5rem;margin:0 0 4px}.sub{color:var(--muted);font-size:.9rem;margin:0 0 16px}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(140px,1fr));gap:12px;margin-bottom:18px}
.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:12px 14px}
.card .k{font-size:.74rem;color:var(--muted);text-transform:uppercase;letter-spacing:.03em}
.card .v{font-size:1.5rem;font-weight:700}
.controls{display:flex;gap:10px;flex-wrap:wrap;align-items:center;margin-bottom:14px}
.controls input,.controls select{font:inherit;padding:7px 10px;border:1px solid var(--line);border-radius:8px;background:var(--card)}
.controls input{flex:1;min-width:200px}.count{color:var(--muted);font-size:.85rem;margin-left:auto}
.fam{background:var(--card);border:1px solid var(--line);border-radius:12px;margin-bottom:14px;overflow:hidden}
.fam.new{border-left:4px solid #be123c}
.fhead{display:flex;flex-wrap:wrap;gap:10px;align-items:center;padding:12px 16px;cursor:pointer}
.badge{border-radius:6px;padding:2px 8px;font-size:.74rem;font-weight:700;color:#fff}
.metric{font-size:.82rem;color:var(--muted)}.metric b{color:var(--ink)}
.newtag{background:#fee2e2;color:#991b1b;border-radius:5px;padding:1px 7px;font-size:.72rem;font-weight:700}
.hint{padding:0 16px 10px;color:var(--muted);font-size:.82rem;font-style:italic}
.sets{margin-top:4px;font-style:normal}
.sets summary{cursor:pointer}
.evbars{display:grid;grid-template-columns:repeat(auto-fit,minmax(110px,1fr));gap:8px;padding:0 16px 12px}
.evbar .lab{font-size:.72rem;color:var(--muted)}.evbar .tr{background:#f1f5f9;border-radius:4px;height:8px;overflow:hidden;margin-top:2px}
.evbar .fl{height:100%;background:var(--accent);border-radius:4px}
.fbody{display:none;border-top:1px solid var(--line);padding:12px 16px}
.fam.open .fbody{display:block}
.toggle{margin-bottom:10px}.toggle button{font:inherit;padding:5px 12px;border:1px solid var(--line);background:var(--card);border-radius:7px;cursor:pointer}
.toggle button.active{background:var(--accent);color:#fff;border-color:var(--accent)}
.codegrid{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:12px}
.codepanel{border:1px solid var(--line);border-radius:8px;overflow:hidden}
.codepanel .ttl{background:#f8fafc;padding:7px 10px;font-size:.78rem;border-bottom:1px solid var(--line)}
.codepanel .ttl .m{font-weight:600}.codepanel .ttl .loc{color:var(--muted)}
.proj{display:inline-block;background:#f1f5f9;border-radius:5px;padding:1px 6px;font-size:.7rem;color:#475569}
pre{margin:0;padding:10px;font-family:ui-monospace,Consolas,monospace;font-size:.76rem;overflow-x:auto;background:#fbfcfe;white-space:pre;max-height:420px}
.foot{color:var(--muted);font-size:.78rem;margin-top:16px}
.empty{padding:24px;text-align:center;color:var(--muted)}
.edges{margin-top:12px;border-top:1px solid var(--line);padding-top:10px}
.edges .ttl{font-size:.8rem;font-weight:600;margin-bottom:6px}
.edges table{width:100%;border-collapse:collapse;font-size:.76rem}
.edges th{text-align:left;color:var(--muted);font-weight:600;padding:4px 8px;border-bottom:1px solid var(--line)}
.edges td{padding:4px 8px;border-bottom:1px solid var(--line);vertical-align:top}
.edges .pair{font-weight:600;white-space:nowrap}
.group{background:var(--card);border:1px dashed var(--line);border-radius:12px;padding:12px 16px;margin-bottom:14px;cursor:pointer;color:var(--muted)}
.group b{color:var(--ink)}
.topic{margin:-8px 0 14px 24px;padding:8px 14px;border-left:3px solid var(--line);color:var(--muted);font-size:.85rem;cursor:pointer}
.sub-fam{margin-left:24px}
.evcap{padding:0 16px 4px;font-size:.78rem;color:var(--muted)}
</style></head>
<body><div class="wrap">
<h1>[[Title]]</h1>
<p class="sub" id="sub"></p>
<div class="cards" id="cards"></div>
<div class="controls">
<select id="kind"><option value="">[[AllKinds]]</option></select>
<select id="review" aria-label="[[Review]]"><option value="">[[AllReviews]]</option><option value="Extract">[[Extract]]</option><option value="Inspect">[[Inspect]]</option><option value="Informational">[[Informational]]</option><option value="Block">[[Blocks]]</option></select>
<input id="search" type="search" placeholder="[[Search]]">
<span class="count" id="count"></span>
</div>
<div id="fams"></div>
<div id="copies"></div>
<div id="fragments"></div>
<div class="foot" id="foot"></div>
</div>
<script>
const DATA=__DATA__;
const COLOR={ExactT1:"var(--t1)",RenamedT2:"var(--t2)",ParametricT2P:"var(--t2p)",GappedT3:"var(--t3)",SemanticT4:"#7c3aed",BehaviorDivergent:"#be185d",ShapeOnly:"var(--shape)",GuardLike:"var(--guard)",SharedFile:"var(--shape)",FrameworkTemplate:"var(--shape)"};
const esc=s=>String(s).replace(/[&<>"]/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;"}[c]));
const few=a=>a.slice(0,8).join(", ")+(a.length>8?` … +${a.length-8}`:"");
const fmt=n=>Number(n).toLocaleString("[[Locale]]");
const OPEN={};
document.getElementById("kind").insertAdjacentHTML("beforeend",[...new Set(DATA.families.map(f=>f.kind))].map(k=>`<option value="${k}">${esc(DATA.kinds[k])}</option>`).join(""));
const shortOwner=o=>o.split(".").slice(-1)[0];
document.getElementById("sub").innerHTML=`[[Methods]] ${DATA.units?fmt(DATA.units):0} / [[Files]] ${fmt(DATA.files)} / [[Projects]] ${DATA.projects} · ${DATA.elapsedSeconds}s · [[Loader]] ${esc(DATA.loader)} · [[Families]] ${DATA.families.length}`;
if(DATA.semantic.length)document.getElementById("sub").insertAdjacentHTML("afterend",DATA.semantic.map(s=>`<div class="sub">${esc(s)}</div>`).join(""));
if(DATA.warnings.length)document.getElementById("sub").insertAdjacentHTML("afterend",DATA.warnings.map(w=>`<div class="sub">⚠ ${esc(w)}</div>`).join(""));
const logical=DATA.families.filter(f=>f.logical).length;
const newCount=DATA.families.filter(f=>f.isNew).length;
document.getElementById("cards").innerHTML=[["[[CardFamilies]]",DATA.families.length,""],["[[CardLogical]]",logical,"T1–T4"],["[[CardNew]]",newCount,"[[CardBaseline]]"],["[[CardProjects]]",DATA.projects,""],["[[CardMethods]]",fmt(DATA.units),""],["[[CardTime]]",DATA.elapsedSeconds+"s",""]].map(([k,v,n])=>`<div class="card"><div class="k">${k}</div><div class="v">${v}</div><div class="k">${n}</div></div>`).join("");
function evBars(e){if(!e)return '<div class="metric">[[Exact]]</div>';const it=[["Struct",e.struct],["Token",e.token],["Containment",e.containment],["ApiJaccard",e.apiJaccard],["Score",e.score]];if(e.cos>0)it.push(["Cos",e.cos]);return '<div class="evbars">'+it.map(([l,v])=>`<div class="evbar"><div class="lab">${l} · ${Number(v).toFixed(3)}</div><div class="tr"><div class="fl" style="width:${Math.round(v*100)}%"></div></div></div>`).join("")+'</div>';}
function codePanel(m,mode){const code=mode==="norm"?(m.normalized||"[[NoNormalized]]"):m.original;return `<div class="codepanel"><div class="ttl"><span class="m">${esc(shortOwner(m.owner))}.${esc(m.name)}</span> <span class="loc">${esc(m.file)}:${m.line}</span> <span class="proj">${esc(m.project)}</span></div><pre>${esc(code)}</pre></div>`;}
function edgesHtml(f){if(!f.edges||!f.edges.length)return "";
const rows=f.edges.slice(0,60).map(e=>{const ev=e.evidence?`S ${e.evidence.struct.toFixed(2)} · T ${e.evidence.token.toFixed(2)} · C ${e.evidence.containment.toFixed(2)} · A ${e.evidence.apiJaccard.toFixed(2)} · score ${e.evidence.score.toFixed(2)}${e.evidence.cos>0?" · cos "+e.evidence.cos.toFixed(3):""}`:"[[SameHash]]";
const fr=(e.fragments||[]).map(x=>`${x.aStart}–${x.aEnd} ≈ ${x.bStart}–${x.bEnd}`).join("; ");
return `<tr><td class="pair">${esc(e.a)} ↔ ${esc(e.b)}</td><td><span class="badge" style="background:${COLOR[e.kind]}">${esc(e.kindLabel)}</span></td><td>${ev}</td><td>${esc(fr)}</td></tr>`;}).join("");
const more=f.edges.length>60?`<div class="metric">… [[More]] ${f.edges.length-60}</div>`:"";
return `<div class="edges"><div class="ttl">[[Links]] (${f.edges.length}): [[LinksAbout]]</div><table><thead><tr><th>[[Pair]]</th><th>[[Kind]]</th><th>[[Similarity]]</th><th>[[FragmentLines]]</th></tr></thead><tbody>${rows}</tbody></table>${more}</div>`;}
function famHtml(f,idx){const open=f._open;const mode=f._mode||"orig";
const head=`<div class="fhead" data-idx="${idx}"><span class="badge" style="background:${COLOR[f.kind]}">${esc(f.kindLabel)}</span>${f.isNew?'<span class="newtag">[[New]]</span>':''}<span class="metric">[[Methods]] <b>${f.memberCount}</b></span><span class="metric">[[Priority]] <b>${fmt(f.priority)}</b></span><span class="metric">[[FanIn]] <b>${f.fanIn}</b></span>${f.isMixed?'<span class="metric">[[Mixed]]</span>':f.isTest?'<span class="metric">[[Test]]</span>':''}<span class="metric" style="margin-left:auto">${open?"▲":"▼"}</span></div>`;
const advice={Extract:"[[Extract]]",Inspect:"[[Inspect]]",Informational:"[[Informational]]"}[f.review];
const ci=!f.change?"":esc(f.change)+(f.blocks?" · [[FailsBuild]]":"")+" "+esc(few(f.added||[]))+" · ";
const sat=!f.copySets&&f.satellites&&f.satellites.length?` · [[Satellites]]: ${esc(few(f.satellites))}`:"";
const inSets=(f.copySets||[]).reduce((n,s)=>n+s.count,0);
const sets=f.copySets?`<details class="sets"><summary>[[Sets]]: ${f.copySets.length}, [[SetsMethods]] ${inSets} [[Of]] ${f.memberCount}</summary>${f.copySets.map(s=>`<div>${s.count} × ${esc(s.names)}${s.literals?" · [[LiteralsDiffer]]":""}</div>`).join("")}</details>`:"";
const hint=`<div class="hint"><b>${advice}</b> · ${ci}${esc(f.hint)}${f.refactorLocation?" · [[Place]]: "+esc(f.refactorLocation):""}${sat}${f.advice?"<br>"+esc(f.advice):""}${f.cost?"<br>"+esc(f.cost):""}${sets}</div>`;
const evcap=f.evidencePair?`<div class="evcap">[[PairSimilarity]] ${esc(f.evidencePair[0])} ↔ ${esc(f.evidencePair[1])} [[Strongest]]:</div>`:"";
const panels=f.members.map(m=>codePanel(m,mode)).join("");
const more=f.memberCount>f.members.length?`<div class="metric">… [[More]] ${f.memberCount-f.members.length}</div>`:"";
const body=`<div class="fbody"><div class="toggle"><button data-mode="orig" data-idx="${idx}" class="${mode==="orig"?"active":""}">[[Original]]</button> <button data-mode="norm" data-idx="${idx}" class="${mode==="norm"?"active":""}">[[Normalized]]</button></div><div class="codegrid">${panels}</div>${more}${edgesHtml(f)}</div>`;
return `<div class="fam ${f.isNew?"new":""} ${open?"open":""}">${head}${hint}${evcap}${evBars(f.evidence)}${body}</div>`;}
function renderSection(id,title){const c=document.getElementById(id),d=DATA[id];if(!d||document.getElementById("kind").value||document.getElementById("review").value){c.innerHTML="";return;}
const q=document.getElementById("search").value.trim().toLowerCase();const items=d.items.filter(f=>!q||f.members.some(m=>(m.owner+" "+m.name+" "+m.file+" "+m.project).toLowerCase().includes(q)));
if(q&&!items.length){c.innerHTML="";return;}
const open=OPEN[id]??(!!q&&items.length<=20);
c.innerHTML=`<div class="group" data-open="${open}"><b>${title}</b> · ${q?items.length+" [[Of]] ":""}${esc(d.about.slice(d.about.indexOf(":")+2))} ${items.length?open?"▲":"▼":""}</div>`+(open?items.map(f=>`<div class="fam open"><div class="fhead" style="cursor:default"><b>${esc(f.owners.map(shortOwner).join(" ↔ "))}</b><span class="metric">[[Methods]] <b>${f.count}</b></span><span class="metric">${esc(f.size)}</span></div><div class="fbody"><div class="codegrid">${f.members.map(m=>codePanel(m,"orig")).join("")}</div>${f.count>f.members.length?`<div class="metric">… [[More]] ${f.count-f.members.length}</div>`:""}</div></div>`).join(""):"");
c.querySelector(".group").addEventListener("click",()=>{OPEN[id]=!open;renderSection(id,title);});}
function render(){renderSection("copies",DATA.copies?.title);renderSection("fragments",DATA.fragments?.title);const review=document.getElementById("review").value;const kf=document.getElementById("kind").value;const q=document.getElementById("search").value.trim().toLowerCase();
let list=DATA.families.map((f,i)=>({f,i})).filter(({f})=>{if(review==="Block"?!f.blocks:review&&f.review!==review)return false;if(kf&&f.kind!==kf)return false;if(!q)return true;return f.members.some(m=>(m.owner+" "+m.name+" "+m.file+" "+m.project).toLowerCase().includes(q))||f.kindLabel.toLowerCase().includes(q);});
document.getElementById("count").textContent=`${list.length} [[Of]] ${DATA.families.length}`;
const c=document.getElementById("fams");
if(!list.length){c.innerHTML='<div class="empty">[[NothingFound]]</div>';return;}
const narrowed=kf||q||review;
const groups=DATA.informational.map(g=>({...g,items:list.filter(({f})=>!f.logical&&f.group===g.kind)})).filter(g=>g.items.length);
const topics=[];list.filter(({f})=>f.logical).forEach(x=>{const last=topics[topics.length-1];if(last&&x.f.topic&&last[0].f.topic===x.f.topic)last.push(x);else topics.push([x]);});
c.innerHTML=topics.map(([lead,...rest])=>{const head=famHtml(lead.f,lead.i);if(!rest.length)return head;const id=lead.f.topic,open=OPEN[id]??rest.some(({f})=>f.blocks);
return head+`<div class="topic" data-topic="${id}" data-open="${open}">${open?"▾":"▸"} [[TopicMore]] ${rest.length}. ${esc([...new Set(rest.map(({f})=>f.members[0].name))].slice(0,8).join(", "))}. [[TopicTogether]]</div>`+(open?`<div class="sub-fam">${rest.map(({f,i})=>famHtml(f,i)).join("")}</div>`:"");}).join("")+groups.map(g=>{const open=OPEN[g.kind]??(kf===g.kind||g.kind==="NearCopy"&&(kf==="BehaviorDivergent"||review==="Inspect")||!!q&&g.items.length<=20);
return `<div class="group" data-kind="${g.kind}" data-open="${open}"><b>${esc(g.title)}</b> · ${g.kind==="NearCopy"?"[[Pairs]]":"[[Groups]]"} ${g.items.length}${narrowed?" [[Of]] "+DATA.families.filter(f=>f.group===g.kind).length:""}, [[Methods]] ${g.methods} · ${esc(g.reason)}${g.fragments?` · [[CanExtract]] ${g.fragments}`:""} ${open?"▲":"▼"}</div>`+(open?g.items.map(({f,i})=>famHtml(f,i)).join(""):"");}).join("");
c.querySelectorAll(".group").forEach(el=>el.addEventListener("click",()=>{OPEN[el.dataset.kind]=el.dataset.open!=="true";render();}));
c.querySelectorAll(".topic").forEach(el=>el.addEventListener("click",()=>{OPEN[el.dataset.topic]=el.dataset.open!=="true";render();}));
c.querySelectorAll(".fhead").forEach(el=>el.addEventListener("click",()=>{const i=+el.dataset.idx;DATA.families[i]._open=!DATA.families[i]._open;render();}));
c.querySelectorAll(".toggle button").forEach(el=>el.addEventListener("click",e=>{e.stopPropagation();const i=+el.dataset.idx;DATA.families[i]._mode=el.dataset.mode;DATA.families[i]._open=true;render();}));}
document.getElementById("review").addEventListener("change",render);
document.getElementById("kind").addEventListener("change",render);
document.getElementById("search").addEventListener("input",render);
document.getElementById("foot").textContent=`DupLens ${DATA.toolVersion} · [[Generated]] ${DATA.generatedAtUtc} · [[Legend]]`;
render();
</script>
</body></html>
""";
}
