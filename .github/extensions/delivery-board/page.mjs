export const PAGE = String.raw`<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Delivery board</title>
<style>
:root {
  --status-bar-color: var(--background-color-default, #ffffff);
  --bg: var(--background-color-default, #ffffff);
  --fg: var(--text-color-default, #1f2328);
  --muted: var(--text-color-muted, #59636e);
  --border: var(--border-color-default, #d1d9e0);
  --green: var(--true-color-green, #1a7f37);
  --green-soft: var(--true-color-green-muted, rgba(26,127,55,.12));
  --red: var(--true-color-red, #d1242f);
  --red-soft: var(--true-color-red-muted, rgba(209,36,47,.12));
  --yellow: var(--true-color-yellow, #9a6700);
  --yellow-soft: var(--true-color-yellow-muted, rgba(154,103,0,.12));
  --blue: var(--true-color-blue, #0969da);
  --purple: var(--true-color-purple, #8250df);
  --purple-soft: var(--true-color-purple-muted, rgba(130,80,223,.12));
  --gray-soft: rgba(127,127,127,.12);
}
* { box-sizing: border-box; }
body { margin: 0; background: var(--bg); color: var(--fg); font-family: var(--font-sans, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif); font-size: var(--text-body-medium, 14px); line-height: var(--leading-body-medium, 20px); }
a { color: var(--blue); text-decoration: none; }
a:hover { text-decoration: underline; }
a:focus-visible, button:focus-visible { outline: 2px solid var(--color-focus-outline, var(--blue)); outline-offset: 2px; }
main { max-width: 1100px; margin: 0 auto; padding: 20px 24px 40px; }
header { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
h1 { font-size: var(--text-title-medium, 20px); font-weight: var(--font-weight-semibold, 600); margin: 0; flex: 1; }
h2 { font-size: var(--text-body-large, 16px); font-weight: var(--font-weight-semibold, 600); margin: 28px 0 10px; display: flex; align-items: center; gap: 8px; }
h2 .count { font-size: 12px; color: var(--muted); font-weight: 400; background: var(--gray-soft); border-radius: 10px; padding: 0 8px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
button { font: inherit; color: var(--fg); background: transparent; border: 1px solid var(--border); border-radius: 6px; padding: 4px 12px; cursor: pointer; }
button:hover { background: var(--gray-soft); }
.session-link { display: inline-flex; align-items: center; gap: 6px; border: 1px solid var(--border); border-radius: 6px; padding: 3px 10px; font-size: 12px; color: var(--fg); overflow-wrap: anywhere; }
.session-link:hover { background: var(--gray-soft); text-decoration: none; }
.session-link::before { content: ""; width: 8px; height: 8px; border-radius: 50%; background: var(--blue); flex: none; }
.orchestrator { margin-top: 16px; border: 1px solid var(--border); border-radius: 10px; padding: 14px 16px; display: flex; align-items: center; gap: 14px; background: linear-gradient(90deg, var(--purple-soft), transparent 70%); }
.orchestrator.none { background: linear-gradient(90deg, var(--yellow-soft), transparent 70%); }
.orchestrator .icon { width: 36px; height: 36px; border-radius: 50%; display: grid; place-items: center; background: var(--purple); color: #fff; font-weight: 700; flex: none; }
.orchestrator.none .icon { background: var(--yellow); }
.orchestrator .body { flex: 1; min-width: 0; }
.orchestrator .name { font-weight: var(--font-weight-semibold, 600); }
.tiles { display: grid; grid-template-columns: repeat(auto-fit, minmax(130px, 1fr)); gap: 10px; margin-top: 16px; }
.tile { border: 1px solid var(--border); border-radius: 10px; padding: 10px 14px; }
.tile .value { font-size: 24px; font-weight: 600; line-height: 30px; }
.tile .label { color: var(--muted); font-size: 12px; }
.tile.blocked .value { color: var(--red); }
.tile.ready .value { color: var(--green); }
.attention { border: 1px solid var(--red); border-radius: 10px; overflow: hidden; }
.attention .row { display: flex; gap: 12px; align-items: center; padding: 10px 14px; border-top: 1px solid var(--border); }
.attention .row:first-child { border-top: 0; }
.attention .row .what { flex: 1; min-width: 0; }
.attention .reason { color: var(--muted); font-size: 12px; }
.kanban { display: grid; grid-auto-flow: column; grid-auto-columns: minmax(240px, 1fr); gap: 12px; overflow-x: auto; padding: 2px 2px 10px; }
.kanban:focus-visible { outline: 2px solid var(--color-focus-outline, var(--blue)); }
.column { display: flex; flex-direction: column; min-width: 0; max-height: max(360px, 68vh); padding: 8px; border: 1px solid var(--border); border-radius: 10px; background: var(--gray-soft); }
.column h3 { display: flex; align-items: center; gap: 8px; font-size: var(--text-body-medium, 14px); margin: 0 0 8px; }
.column .count { font-size: 12px; color: var(--muted); font-weight: 400; border: 1px solid var(--border); border-radius: 10px; padding: 0 6px; }
.column-cards { display: grid; gap: 8px; overflow-y: auto; padding: 2px; }
.card { background: var(--bg); border: 1px solid var(--border); border-radius: 8px; padding: 10px 12px; display: flex; flex-direction: column; gap: 8px; overflow-wrap: anywhere; }
.card .top { display: flex; flex-wrap: wrap; align-items: flex-start; gap: 6px; }
.card .title { font-weight: var(--font-weight-semibold, 600); min-width: 0; }
.card .next { font-size: 13px; }
.card .next b { font-weight: 600; }
.pill { display: inline-block; align-self: flex-start; font-size: 11px; font-weight: 600; border-radius: 10px; padding: 1px 8px; text-transform: capitalize; }
.pill.waiting { color: var(--yellow); background: var(--yellow-soft); }
.pill.blocked, .pill.failing { color: var(--red); background: var(--red-soft); }
.pill.green, .pill.merged { color: var(--green); background: var(--green-soft); }
.pill.pending { color: var(--yellow); background: var(--yellow-soft); }
.pr-line { display: flex; flex-direction: column; gap: 4px; border-top: 1px dashed var(--border); padding-top: 8px; }
.pr-line .head { display: flex; flex-wrap: wrap; align-items: baseline; gap: 4px 8px; font-size: 13px; }
.stepper { display: grid; grid-template-columns: repeat(6, 1fr); gap: 3px; }
.stepper span { height: 6px; border-radius: 3px; background: var(--gray-soft); }
.stepper span.on { background: var(--green); }
.stepper span.now { background: var(--blue); }
.stepper.blocked span.now { background: var(--red); }
.table-scroll { overflow-x: auto; margin-top: 10px; }
table { width: 100%; border-collapse: collapse; }
th { text-align: left; font-size: 12px; color: var(--muted); font-weight: 600; padding: 6px 8px; border-bottom: 1px solid var(--border); }
td { padding: 8px; border-bottom: 1px solid var(--border); vertical-align: top; }
td.num { width: 60px; white-space: nowrap; }
.grid2 { display: grid; grid-template-columns: 1fr 1fr; gap: 24px; }
@media (max-width: 800px) { .grid2 { grid-template-columns: 1fr; } }
.feed { list-style: none; padding: 0; margin: 0; }
.feed li { display: grid; grid-template-columns: 80px 1fr; gap: 10px; padding: 6px 0; border-bottom: 1px solid var(--border); font-size: 13px; }
.labels { display: flex; flex-wrap: wrap; gap: 4px; }
.label-chip { font-size: 11px; border: 1px solid var(--border); border-radius: 10px; padding: 0 6px; color: var(--muted); }
.error { border: 1px solid var(--red); background: var(--red-soft); border-radius: 8px; padding: 8px 12px; margin-top: 12px; }
.empty { color: var(--muted); padding: 14px; border: 1px dashed var(--border); border-radius: 10px; text-align: center; }
details summary { cursor: pointer; color: var(--muted); margin-top: 20px; }
</style>
</head>
<body>
<main>
  <header>
    <h1 id="repo">Delivery board</h1>
    <span class="muted small" id="refreshed"></span>
    <button id="refresh" type="button">Refresh</button>
  </header>
  <div id="error"></div>
  <section id="orchestrator"></section>
  <section class="tiles" id="tiles" aria-label="Summary"></section>
  <section id="attention-section"></section>
  <h2 id="kanban-heading">Delivery stages</h2>
  <p id="backlog-note" class="muted small" hidden></p>
  <div class="kanban" id="kanban" role="region" aria-labelledby="kanban-heading" tabindex="0"></div>
  <details>
    <summary>Open pull requests (<span id="pr-count"></span>)</summary>
    <div class="table-scroll" id="prs"></div>
  </details>
  <div class="grid2">
    <section><h2>Recently merged</h2><div id="merged"></div></section>
    <section><h2>Activity</h2><ul class="feed" id="events"></ul></section>
  </div>
</main>
<script>
const STEPS = ["Open", "Reviewed", "Fixed", "Green", "Ready", "Merged"];
const COLUMNS = [
  ["backlog", "Backlog"], ["ready", "Ready"], ["inProgress", "In progress"], ["inReview", "In review"],
  ["readyToMerge", "Ready to merge"], ["blocked", "Blocked / waiting"], ["done", "Done"],
];
function el(tag, attrs, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key === "class") node.className = value; else node.setAttribute(key, String(value));
  }
  for (const child of children.flat(Infinity)) if (child !== undefined && child !== null && child !== false) node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  return node;
}
function link(href, text, cls) {
  if (!href) return el("span", { class: cls }, text);
  const external = /^https:/.test(href);
  return el("a", { href, class: cls, target: external ? "_blank" : "_top", rel: external ? "noopener noreferrer" : undefined }, text);
}
function sessionButton(url, label) { return url ? link(url, label || "Open session", "session-link") : null; }
function ago(iso) {
  if (!iso) return "";
  const minutes = Math.round((Date.now() - new Date(iso).getTime()) / 60000);
  if (minutes < 1) return "just now";
  if (minutes < 60) return minutes + "m ago";
  const hours = Math.round(minutes / 60);
  return hours < 48 ? hours + "h ago" : Math.round(hours / 24) + "d ago";
}
function stepper(stage, blocked) {
  const bar = el("div", { class: "stepper" + (blocked ? " blocked" : ""), role: "img", "aria-label": "Stage: " + STEPS[Math.min(stage, 5)] });
  STEPS.forEach((_, i) => bar.append(el("span", { class: i < stage ? "on" : i === stage ? (stage === 5 ? "on" : "now") : "" })));
  return bar;
}
function pullRequestLine(pr) {
  return el("div", { class: "pr-line" },
    el("div", { class: "head" }, link(pr.url, "PR #" + pr.number), pr.title || null,
      pr.state === "merged" ? el("span", { class: "pill merged" }, "merged") : null),
    pr.state === "unknown" ? null : stepper(pr.stage, /fail|conflict/i.test(pr.next)),
    pr.next ? el("div", { class: "small muted" }, pr.next) : null);
}
function workstreamCard(ws) {
  return el("article", { class: "card" },
    el("div", { class: "top" },
      el("div", { class: "title" }, ws.title),
      ws.status === "blocked" || ws.status === "waiting" ? el("span", { class: "pill " + ws.status }, ws.status) : null),
    ws.trackingIssues.length ? el("div", { class: "small" }, "Tracks ", ws.trackingIssues.map((i, n) => [n ? ", " : "", link(i.url, "#" + i.number), i.state === "closed" ? " (closed)" : ""])) : el("div", { class: "small", style: "color:var(--red)" }, "No tracking issue"),
    ws.next ? el("div", { class: "next" }, el("b", {}, "Next: "), ws.next) : null,
    ws.pullRequests.map(pullRequestLine),
    el("div", { class: "top small muted" },
      el("span", {}, "Updated " + ago(ws.updatedAt)),
      sessionButton(ws.sessionUrl, ws.sessionName)));
}
function issueCard(issue) {
  return el("article", { class: "card" },
    link(issue.url, "#" + issue.number + " " + issue.title, "title"),
    issue.labels.length ? el("div", { class: "labels" }, issue.labels.map((label) => el("span", { class: "label-chip" }, label))) : null,
    issue.pullRequests.length ? issue.pullRequests.map(pullRequestLine) : el("div", { class: "small muted" }, "Not queued for delivery"),
    el("div", { class: "small muted" }, "Updated " + ago(issue.updatedAt)));
}
function renderKanban(columns) {
  const kanban = document.getElementById("kanban");
  const scrollPositions = Array.from(kanban.querySelectorAll(".column-cards"), (list) => list.scrollTop);
  kanban.replaceChildren(...COLUMNS.map(([key, label]) => {
    const cards = columns[key];
    const heading = "column-" + key;
    return el("section", { class: "column", "aria-labelledby": heading },
      el("h3", { id: heading }, label, el("span", { class: "count" }, cards.length)),
      el("div", { class: "column-cards" }, cards.length
        ? cards.map((card) => card.kind === "workstream" ? workstreamCard(card.item) : issueCard(card.item))
        : el("p", { class: "small muted" }, "No items")));
  }));
  kanban.querySelectorAll(".column-cards").forEach((list, index) => {
    if (scrollPositions[index]) list.scrollTop = scrollPositions[index];
  });
}
function render(s) {
  document.getElementById("repo").textContent = "Delivery board · " + s.repository;
  document.getElementById("refreshed").textContent = "Updated " + ago(s.refreshedAt);
  const err = document.getElementById("error");
  err.replaceChildren(s.githubError ? el("div", { class: "error" }, "GitHub data is unavailable: " + s.githubError) : "");

  const o = s.orchestrator;
  document.getElementById("orchestrator").replaceChildren(o
    ? el("div", { class: "orchestrator" }, el("div", { class: "icon", "aria-hidden": "true" }, "★"),
        el("div", { class: "body" }, el("div", { class: "name" }, "Main orchestrator: " + (o.name || o.sessionId)),
          el("div", { class: "small muted" }, "Since " + ago(o.claimedAt) + ". Ready issues are routed here for delivery.")),
        sessionButton(o.sessionUrl, "Open orchestrator"))
    : el("div", { class: "orchestrator none" }, el("div", { class: "icon", "aria-hidden": "true" }, "?"),
        el("div", { class: "body" }, el("div", { class: "name" }, "No main orchestrator"),
          el("div", { class: "small muted" }, "Claim the role when there is a ready issue to deliver."))));

  const c = s.counts;
  document.getElementById("tiles").replaceChildren(
    ...[["Active", c.active, ""], ["Waiting", c.waiting, ""], ["Blocked", c.blocked, c.blocked ? "blocked" : ""],
        ["Open PRs", c.openPullRequests, ""], ["Ready to merge", c.readyToMerge, c.readyToMerge ? "ready" : ""], ["Issues in flight", c.issuesInFlight, ""], ["Open issues", c.openIssues + (s.issuesTruncated ? "+" : ""), ""]]
      .map(([label, value, cls]) => el("div", { class: "tile " + cls }, el("div", { class: "value" }, value), el("div", { class: "label" }, label))));

  document.getElementById("attention-section").replaceChildren(s.attention.length
    ? el("div", {}, el("h2", {}, "Needs attention ", el("span", { class: "count" }, s.attention.length)),
        el("div", { class: "attention" }, s.attention.map((a) => el("div", { class: "row" },
          el("div", { class: "what" }, link(a.url, a.title), el("div", { class: "reason" }, a.reason)),
          sessionButton(a.sessionUrl)))))
    : "");

  const backlogNote = document.getElementById("backlog-note");
  backlogNote.hidden = !s.issuesTruncated;
  backlogNote.textContent = "Only the most recently updated open issues and tracked issues are shown. GitHub has " + c.openIssues + " open issues.";
  renderKanban(s.columns);

  document.getElementById("pr-count").textContent = s.pullRequests.length;
  document.getElementById("prs").replaceChildren(s.pullRequests.length
    ? el("table", {}, el("thead", {}, el("tr", {}, ["#", "Pull request", "Checks", "Review", "Next step", ""].map((h) => el("th", {}, h)))),
        el("tbody", {}, s.pullRequests.map((pr) => el("tr", {},
          el("td", { class: "num" }, link(pr.url, "#" + pr.number)),
          el("td", {}, pr.title, el("div", { class: "small muted" }, pr.author + " · " + ago(pr.updatedAt) + (pr.workstream ? " · " + pr.workstream : ""))),
          el("td", {}, el("span", { class: "pill " + pr.checks }, pr.checks)),
          el("td", { class: "small" }, pr.copilotReviews ? (pr.unresolvedThreads ? pr.unresolvedThreads + " open" : "Resolved") : "Not yet"),
          el("td", { class: "small" }, pr.next),
          el("td", {}, sessionButton(pr.sessionUrl, "Session"))))))
    : el("div", { class: "empty" }, "No open pull requests."));

  document.getElementById("merged").replaceChildren(s.merged.length
    ? el("table", {}, el("tbody", {}, s.merged.map((pr) => el("tr", {},
        el("td", { class: "num" }, link(pr.url, "#" + pr.number)), el("td", {}, pr.title), el("td", { class: "small muted" }, ago(pr.mergedAt))))))
    : el("div", { class: "empty" }, "Nothing merged recently."));

  document.getElementById("events").replaceChildren(...(s.events.length
    ? s.events.map((e) => el("li", {}, el("span", { class: "muted small" }, ago(e.at)), el("span", {}, e.workstream ? el("b", {}, e.workstream + ": ") : "", e.note)))
    : [el("li", { class: "muted" }, "No activity recorded yet.")]));
}
async function load(refresh) {
  const response = await fetch(refresh ? "./api/refresh" : "./api/state", { method: refresh ? "POST" : "GET" });
  if (response.ok) render(await response.json());
}
document.getElementById("refresh").addEventListener("click", () => load(true));
const events = new EventSource("./events");
events.addEventListener("state", (e) => render(JSON.parse(e.data)));
load(false);
setInterval(() => load(false), 30000);
</script>
</body>
</html>`;
