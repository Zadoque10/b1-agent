(() => {
  "use strict";

  const $ = (id) => document.getElementById(id);

  const PROMPTS = [
    { tag: "COLLECTIONS", q: "Who should I call first today about overdue invoices?", brief: "overdue" },
    { tag: "QUOTATION · YOU CONFIRM", q: "Prepare a quotation for Parameter Technology: 2 x A00001 and 20 x A00005." },
    { tag: "PAYMENT REMINDER · NOT SENT", q: "Write a payment reminder to Microchips Semiconductor." },
    { tag: "CREDIT", q: "Can we accept a new order of $8,000 from Norm Thompson?" },
    { tag: "DELIVERY", q: "When can we ship 15 units of A00003?" },
    { tag: "PURCHASING", q: "What should I reorder this week, and how much?", brief: "reorder" },
    { tag: "PRICING", q: "What price does Parameter Technology pay for the Rainbow Color Printer 7.5?" }
  ];

  // Without a language model the page still answers what the daily brief already calculated.
  const OFFLINE_PROMPTS = [
    PROMPTS[0],
    { tag: "CREDIT", q: "Which customers are over their credit limit, and what do they owe?", brief: "credit" },
    { tag: "DELIVERY", q: "Which sales orders are late?", brief: "late" },
    PROMPTS.find((p) => p.brief === "reorder")
  ];

  const state = { history: [], request: null, prompts: PROMPTS, featured: 0, health: null, brief: null, tools: [] };

  // ------------------------------------------------------------ helpers
  const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

  function inline(s) {
    return s
      .replace(/`([^`]+)`/g, "<code>$1</code>")
      .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
      .replace(/(^|[\s(])\*([^*\s][^*]*)\*(?=[\s.,;:!?)]|$)/g, "$1<i>$2</i>");
  }

  // Small, safe Markdown subset: paragraphs, lists, tables, bold, inline code. Input is escaped first.
  function markdown(text) {
    const lines = esc(text || "").split(/\r?\n/);
    const out = [];
    let i = 0;
    while (i < lines.length) {
      const line = lines[i];
      if (/^\s*\|.*\|\s*$/.test(line)) {
        const rows = [];
        while (i < lines.length && /^\s*\|.*\|\s*$/.test(lines[i])) rows.push(lines[i++]);
        const cells = (r) => r.trim().replace(/^\||\|$/g, "").split("|").map((c) => inline(c.trim()));
        const body = rows.filter((r) => !/^\s*\|[\s:|-]+\|\s*$/.test(r));
        if (!body.length) continue;
        const [head, ...rest] = body;
        out.push("<div class=\"table-wrap\"><table><thead><tr>" + cells(head).map((c) => `<th>${c}</th>`).join("") + "</tr></thead><tbody>" +
          rest.map((r) => "<tr>" + cells(r).map((c) => `<td>${c}</td>`).join("") + "</tr>").join("") + "</tbody></table></div>");
        continue;
      }
      if (/^\s*([-*]|\d+\.)\s+/.test(line)) {
        const ordered = /^\s*\d+\./.test(line);
        const items = [];
        while (i < lines.length && /^\s*([-*]|\d+\.)\s+/.test(lines[i])) items.push(lines[i++].replace(/^\s*([-*]|\d+\.)\s+/, ""));
        const tag = ordered ? "ol" : "ul";
        out.push(`<${tag}>` + items.map((t) => `<li>${inline(t)}</li>`).join("") + `</${tag}>`);
        continue;
      }
      if (line.trim() === "") { i++; continue; }
      // The first line always belongs to the paragraph: a stray "|" that opens no table must still move us forward.
      const para = [lines[i++].replace(/^#+\s*/, "")];
      while (i < lines.length && lines[i].trim() !== "" && !/^\s*(\||[-*]\s|\d+\.\s)/.test(lines[i])) para.push(lines[i++].replace(/^#+\s*/, ""));
      out.push(`<p>${inline(para.join("<br>"))}</p>`);
    }
    return out.join("");
  }

  async function getJson(url) {
    const res = await fetch(url);
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).detail || "");
    return res.json();
  }

  const formatArgs = (json) => {
    try {
      const obj = JSON.parse(json || "{}");
      const show = (v) => {
        if (typeof v === "string") return `"${v}"`;
        if (Array.isArray(v) && v.every((x) => x && typeof x === "object" && "itemCode" in x && "quantity" in x))
          return v.map((x) => `${x.quantity}×${x.itemCode}`).join(" + ");
        return typeof v === "object" && v !== null ? JSON.stringify(v) : v;
      };
      return Object.entries(obj).map(([k, v]) => `${k}: ${show(v)}`).join(", ");
    } catch { return json; }
  };

  // ------------------------------------------------------------ Service Layer requests
  // The API returns the tools the model called and their arguments. From those we show the requests
  // ServiceLayerClient.cs builds for each tool. They are rebuilt here, not captured from the wire, so no status,
  // row count or timing is shown for them; the only timing on screen is the measured round trip of the question.
  const lit = (s) => `'${String(s ?? "").trim().replaceAll("'", "''")}'`;
  const top = (n) => Math.min(20, Math.max(1, Math.trunc(Number(n)) || 10));

  const DOC_FIELDS = "DocEntry,DocNum,CardCode,CardName,DocDate,DocDueDate,DocTotal,PaidToDate,DocCurrency";
  const BP_FIELDS = "CardCode,CardName,CardType,CurrentAccountBalance,CreditLimit,OpenOrdersBalance,Phone1,EmailAddress,PriceListNum";
  const openDocs = (resource, cardCode, extra = "") =>
    `${resource}?$select=${DOC_FIELDS}&$filter=DocumentStatus eq 'bost_Open'${cardCode ? ` and CardCode eq ${lit(cardCode)}` : ""}${extra}&$orderby=DocDueDate asc`;
  const partner = (cardCode) => `BusinessPartners(${lit(cardCode)})?$select=${BP_FIELDS}`;
  const stock = (itemCode) => `Items(${lit(itemCode)})?$select=ItemCode,ItemName,ItemWarehouseInfoCollection`;
  const prices = (itemCode) => `Items(${lit(itemCode)})?$select=ItemCode,ItemName,ItemPrices`;
  const incoming = (itemCode) =>
    `$crossjoin(PurchaseOrders,PurchaseOrders/DocumentLines)?$expand=…&$filter=… and PurchaseOrders/DocumentLines/ItemCode eq ${lit(itemCode)}`;
  const stockLevels = () => "Items?$select=ItemCode,ItemName,ItemWarehouseInfoCollection&$filter=InventoryItem eq 'tYES' and Valid eq 'tYES'&$orderby=ItemCode";
  const lateOrders = () => openDocs("Orders", null, " and DocDueDate lt '<today>'");

  const SL_REQUESTS = {
    search_business_partners: (a) => [`BusinessPartners?$select=CardCode,CardName,CardType&$filter=contains(CardName,${lit(a.query)}) or contains(CardCode,${lit(a.query)})&$orderby=CardName&$top=${top(a.maxResults)}`],
    get_business_partner: (a) => [partner(a.cardCode)],
    search_items: (a) => [`Items?$select=ItemCode,ItemName,QuantityOnStock&$filter=contains(ItemName,${lit(a.query)}) or contains(ItemCode,${lit(a.query)})&$orderby=ItemCode&$top=${top(a.maxResults)}`],
    get_item_stock: (a) => [stock(a.itemCode)],
    get_open_sales_orders: (a) => [`${openDocs("Orders", a.cardCode)}&$top=${top(a.maxResults)}`],
    get_open_invoices: (a) => [`${openDocs("Invoices", a.cardCode)}&$top=${top(a.maxResults)}`],
    get_ar_aging: (a) => [openDocs("Invoices", a.cardCode)],
    check_credit_for_order: (a) => [partner(a.cardCode), openDocs("Invoices", a.cardCode)],
    check_item_availability: (a) => [stock(a.itemCode), incoming(a.itemCode)],
    get_late_sales_orders: (a) => [`${lateOrders()}&$top=${top(a.maxResults)}`],
    get_reorder_suggestions: () => [stockLevels()],
    get_item_price: (a) => [prices(a.itemCode), ...(a.cardCode ? [partner(a.cardCode)] : [])],
    get_daily_brief: () => [openDocs("Invoices"), lateOrders(), stockLevels(),
      `BusinessPartners?$select=${BP_FIELDS}&$filter=CardType eq 'cCustomer' and (CurrentAccountBalance gt 0 or OpenOrdersBalance gt 0)&$orderby=CardCode`],
    draft_collection_email: (a) => [partner(a.cardCode), openDocs("Invoices", a.cardCode)],
    prepare_sales_quotation: (a) => [partner(a.cardCode),
      ...(Array.isArray(a.lines) ? a.lines : []).flatMap((l) => [prices(l?.itemCode), stock(l?.itemCode), incoming(l?.itemCode)]),
      openDocs("Invoices", a.cardCode)]
  };

  function requestsOf(call) {
    try { return SL_REQUESTS[call.name]?.(JSON.parse(call.arguments || "{}") ?? {}) ?? []; }
    catch { return []; }
  }

  // Escapes the whole request first, then colours string literals and OData keywords.
  const highlight = (path) => esc(path).replace(/(&#39;(?:&#39;&#39;|(?!&#39;).)*&#39;)|(\$[a-z]+)|( (?:eq|or|and|lt|gt) )/g,
    (m, literal) => `<span class="${literal ? "lit" : "op"}">${m}</span>`);

  const monBody = $("monBody");
  const monCount = $("monCount");
  const monitorBox = document.querySelector(".monitor");

  function monitorIdle() {
    monitorBox.classList.remove("live");
    monCount.textContent = "idle";
    monBody.innerHTML = `<p class="mon-empty">After each answer, the tools the model called and their Service Layer requests are listed here.</p>`;
    $("monTime").textContent = "";
  }

  function monitorBegin() {
    monitorBox.classList.add("live");
    monCount.textContent = "working";
    monBody.innerHTML = `<p class="mon-empty">Waiting for the model to choose its tools…</p>`;
    $("monTime").textContent = "";
  }

  function monitorShow(calls, elapsedMs) {
    monitorBox.classList.remove("live");
    monCount.textContent = `${calls.length} tool call${calls.length === 1 ? "" : "s"}`;
    monBody.innerHTML = calls.length
      ? calls.map((c, i) => `<div class="mon-entry" style="animation-delay:${i * 90}ms"><p class="mon-tool">${esc(c.name)}</p>` +
          requestsOf(c).map((p) => `<p class="mon-path"><b>GET</b> /b1s/v1/${highlight(p)}</p>`).join("") + "</div>").join("")
      : `<p class="mon-empty">The model answered without calling a tool.</p>`;
    monBody.scrollTop = 0;
    $("monTime").textContent = `Answered in ${(elapsedMs / 1000).toFixed(1)} s`;
  }

  // ------------------------------------------------------------ scroll progress
  const progress = $("progress");
  const onScroll = () => {
    const max = document.documentElement.scrollHeight - innerHeight;
    progress.style.width = `${max > 0 ? (scrollY / max) * 100 : 0}%`;
  };
  addEventListener("scroll", onScroll, { passive: true });

  // ------------------------------------------------------------ gallery
  const strip = $("strip");

  function setPrompts(prompts) {
    if (state.prompts === prompts && strip.children.length) return;
    state.prompts = prompts;
    strip.innerHTML = "";
    prompts.forEach((p, idx) => {
      const li = document.createElement("li");
      const b = document.createElement("button");
      b.className = "thumb";
      b.type = "button";
      b.innerHTML = `<span class="eyebrow gold">${p.tag}</span><span>${esc(p.q)}</span>`;
      b.addEventListener("click", () => { setFeatured(idx); ask(p.q); });
      li.appendChild(b);
      strip.appendChild(li);
    });
    setFeatured(0);
    empty.querySelector(".suggestions")?.remove();
    const list = document.createElement("div");
    list.className = "suggestions";
    prompts.slice(0, 3).forEach((p) => list.appendChild(askButton(p.q, p.q)));
    empty.appendChild(list);
  }

  function setFeatured(idx) {
    const n = state.prompts.length;
    state.featured = (idx + n) % n;
    const p = state.prompts[state.featured];
    $("featuredQ").textContent = p.q;
    $("featuredTag").textContent = p.tag;
    $("counter").textContent = `${String(state.featured + 1).padStart(2, "0")} / ${String(n).padStart(2, "0")}`;
    [...strip.children].forEach((li, i) => li.firstChild.classList.toggle("active", i === state.featured));
  }

  $("prev").addEventListener("click", () => setFeatured(state.featured - 1));
  $("next").addEventListener("click", () => setFeatured(state.featured + 1));
  $("featuredAsk").addEventListener("click", () => ask(state.prompts[state.featured].q));

  // ------------------------------------------------------------ health + tools
  async function loadHealth() {
    const pill = $("statusPill");
    try {
      const h = await getJson("/api/health");
      state.health = h;
      const source = h.sapMode === "Demo" ? "OEC Computers · Demo" : h.sapLabel;
      $("statusText").textContent = h.llmConfigured ? h.model : "Chat offline";
      pill.classList.remove("ok", "warn", "customer");
      pill.classList.add(h.llmConfigured ? "ok" : "warn");
      if (h.sapMode === "Customer") pill.classList.add("customer");
      $("sapMode").textContent = source;
      $("llmState").textContent = h.llmConfigured ? h.model : "Offline";
      $("modelName").textContent = h.llmConfigured ? h.model : "Offline";
      $("traceSource").textContent = source;
      const refLabel = h.sapMode === "Demo" ? "OEC COMPUTERS · SBODEMOUS" : `${h.sapLabel.split(" on ")[0]}`.toUpperCase();
      $("briefCompany").textContent = h.sapMode === "Demo" ? "OEC COMPUTERS" : refLabel;
      const companyCode = h.sapMode === "Demo" ? "SBODEMOUS" : (h.sapLabel.split(" on ")[0] || "—");
      $("sapCompany").textContent = companyCode;
      const demo = h.sapMode === "Demo";
      $("stripSource").textContent = demo ? "OEC Computers, a sample company" : h.sapLabel;
      $("stripState").textContent = demo ? "Demo data" : "Live company";
      $("stripPill").classList.toggle("live", !demo);
      $("monNote").textContent = demo
        ? "Demo data answers these. They are the requests each tool sends to a real Service Layer."
        : "Rebuilt from the tool calls, using the same queries as the server's client.";
      document.querySelectorAll("#modeChips .chip").forEach((c) =>
        c.classList.toggle("on", c.dataset.mode === (h.sapMode === "Demo" ? "Demo" : "ServiceLayer")));
      $("setup").hidden = h.llmConfigured;
      setPrompts(h.llmConfigured ? PROMPTS : OFFLINE_PROMPTS);
    } catch {
      $("statusText").textContent = "API unreachable";
      pill.classList.remove("ok", "customer");
      pill.classList.add("warn");
    }
  }

  // ------------------------------------------------------------ connection drawer
  const drawer = $("drawer");
  const form = $("connectForm");

  // <dialog> gives us the focus trap, Escape, an inert page behind it and focus back on the opening button.
  function openConnect() {
    drawer.showModal();
    (form.hidden ? $("disconnect") : form.elements.baseUrl).focus();
  }
  $("openConnect").addEventListener("click", openConnect);
  $("closeConnect").addEventListener("click", () => drawer.close());
  // The panel fills the dialog, so a press on the dialog element outside its box is a press on the backdrop.
  drawer.addEventListener("pointerdown", (e) => {
    if (e.target === drawer && e.clientX < drawer.getBoundingClientRect().left) drawer.close();
  });

  function showConnection(c) {
    const closed = c.closed === true;
    const customer = c.kind === "Customer" && !closed;
    state.customer = customer;
    $("connClosed").hidden = !closed;
    $("connectedBox").hidden = !customer;
    form.hidden = customer;
    $("openConnect").hidden = !c.connectionsEnabled && !customer;
    $("openConnect").textContent = customer ? "Change data source" : "Connect your Service Layer";
    $("traceWrites").textContent = c.writesAllowed ? "After you confirm" : "Read-only";
    $("sapWrites").textContent = c.writesAllowed ? (c.kind === "Demo" ? "Demo only" : "After you confirm") : "Read-only";
    if (customer) {
      $("connectedLabel").textContent = c.companyDB;
      $("connectedSub").textContent = `${c.host} · ${c.writesAllowed ? "quotations and orders allowed after confirmation" : "read-only"}`;
    }
  }

  const useDemoData = async () => {
    await fetch("/api/connection", { method: "DELETE" }).catch(() => {});
    await dataSourceChanged();
  };
  $("closedReconnect").addEventListener("click", () => openConnect());
  $("closedDemo").addEventListener("click", useDemoData);

  // A visitor's connection is closed after a while idle, so look again when they come back to the tab.
  document.addEventListener("visibilitychange", () => { if (!document.hidden && state.customer) loadConnection(); });

  async function loadConnection() {
    try { showConnection(await getJson("/api/connection")); } catch { /* keep defaults */ }
  }

  async function dataSourceChanged() {
    resetConversation();
    await Promise.all([loadHealth(), loadConnection(), loadBrief()]);
  }

  form.addEventListener("submit", async (e) => {
    e.preventDefault();
    const err = $("connectError");
    const submit = $("connectSubmit");
    err.hidden = true;
    submit.disabled = true;
    submit.textContent = "Testing the connection…";
    const f = form.elements;
    try {
      const res = await fetch("/api/connection", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          baseUrl: f.baseUrl.value, companyDB: f.companyDB.value, userName: f.userName.value, password: f.password.value,
          allowUntrustedCertificate: f.allowUntrustedCertificate.checked, allowWrites: f.allowWrites.checked
        })
      });
      const body = await res.json().catch(() => ({}));
      if (!res.ok) {
        err.textContent = res.status === 429 ? "Too many attempts. Wait a minute and try again." : (body.detail || "Could not connect.");
        err.hidden = false;
        return;
      }
      f.password.value = "";
      await dataSourceChanged();
      $("disconnect").focus();
    } catch {
      err.textContent = "Could not reach this server.";
      err.hidden = false;
    } finally {
      submit.disabled = false;
      submit.textContent = "Test and connect";
    }
  });

  $("disconnect").addEventListener("click", async () => {
    await useDemoData();
    if (!form.hidden) form.elements.baseUrl.focus();
  });

  async function loadTools() {
    try {
      state.tools = await getJson("/api/tools");
      $("toolCount").textContent = state.tools.length;
      $("toolList").innerHTML = state.tools.map((t) => `<li data-tool="${esc(t.name)}" title="${esc(t.description)}">${esc(t.name)}</li>`).join("");
    } catch { /* console stays empty */ }
  }

  function highlightTools(calls) {
    const used = new Set(calls.map((c) => c.name));
    document.querySelectorAll("#toolList li").forEach((li) => li.classList.toggle("used", used.has(li.dataset.tool)));
  }

  // ------------------------------------------------------------ trace
  const TRACE_START = $("timeline").innerHTML;

  function resetTrace() {
    $("timeline").innerHTML = TRACE_START;
    $("callCount").textContent = "0";
    $("callNote").textContent = "Ask something to see the trace.";
  }

  function renderTrace(question, reply) {
    const calls = reply.toolCalls || [];
    const steps = reply.fromBrief ? [
      ["QUESTION", esc(question)],
      ["API", "<code>GET /api/brief</code> read the open documents, stock and balances."],
      ["RULES", "Tested C# calculated the figures."],
      ["ANSWER", "Laid out by this page. No language model was involved."]
    ] : [
      ["QUESTION", esc(question)],
      ["MODEL", calls.length ? `Decided it needed ${calls.length} tool call${calls.length > 1 ? "s" : ""}.` : "Answered without calling SAP."],
      ...calls.map((c) => ["TOOL CALL", `<code>${esc(c.name)}</code> ${esc(formatArgs(c.arguments))}`]),
      ["ANSWER", calls.length ? "Written by the model from the tool results." : "Written by the model."]
    ];
    $("timeline").innerHTML = steps.map(([l, b], i) =>
      `<li class="live" style="animation-delay:${i * 110}ms"><span class="t-label">${l}</span><span class="t-body">${b}</span></li>`).join("");

    $("callCount").textContent = calls.length;
    $("callNote").textContent = calls.length ? [...new Set(calls.map((c) => c.name))].join(" · ")
      : reply.fromBrief ? "Answered from the daily brief." : "No SAP data was needed for this one.";
  }


  // ------------------------------------------------------------ money
  const money = (v, currency = "USD") => {
    try { return new Intl.NumberFormat("en-US", { style: "currency", currency, maximumFractionDigits: 0 }).format(v); }
    catch { return `${currency} ${Math.round(v).toLocaleString("en-US")}`; }
  };
  const money2 = (v, currency = "USD") => {
    try { return new Intl.NumberFormat("en-US", { style: "currency", currency }).format(v); }
    catch { return `${currency} ${Number(v).toFixed(2)}`; }
  };
  const qty = (v) => Number(v).toLocaleString("en-US", { maximumFractionDigits: 2 });

  // ------------------------------------------------------------ daily brief
  const BUCKETS = [
    ["notYetDue", "Not yet due", "#d8cbb5"],
    ["days1To30", "1–30 days", "#c9a27a"],
    ["days31To60", "31–60 days", "#a07c56"],
    ["days61To90", "61–90 days", "#7c5e40"],
    ["over90", "Over 90", "#3a2a1a"]
  ];

  const listItems = (items, empty) => items.length ? items.join("") : `<li class="none">${empty}</li>`;

  async function loadBrief() {
    try {
      const b = await getJson("/api/brief");
      state.brief = b;
      $("briefRetry").hidden = true;
      const date = new Date(b.date + "T12:00:00");
      $("briefDate").textContent = date.toLocaleDateString("en-US", { weekday: "long", month: "long", day: "numeric" });
      $("agingOverdue").textContent = money(b.receivablesOverdue);
      $("agingSub").textContent = `${b.overdueInvoices} overdue invoice${b.overdueInvoices === 1 ? "" : "s"} · ${money(b.receivablesOpen)} open in total`;

      const total = b.receivablesOpen || 1;
      $("agingBar").innerHTML = BUCKETS.map(([k, , c]) => `<span data-w="${(b.receivablesByAge[k] / total) * 100}" style="background:${c}"></span>`).join("");
      requestAnimationFrame(() => setTimeout(() => $("agingBar").querySelectorAll("span").forEach((s) => (s.style.width = `${s.dataset.w}%`)), 60));
      $("agingLegend").innerHTML = BUCKETS.map(([k, label, c]) => `<li><i style="background:${c}"></i>${label}<b>${money(b.receivablesByAge[k])}</b></li>`).join("");

      $("lateCount").textContent = b.lateOrders;
      $("lateList").innerHTML = listItems(b.lateOrderList.map((o) =>
        `<li><span>#${o.docNum} · ${esc(o.cardName)}</span><span>${o.daysOverdue}d late</span></li>`), "Nothing is late.");

      $("reorderCount").textContent = b.itemsBelowMinimum;
      $("reorderList").innerHTML = listItems(b.topReorders.map((r) =>
        `<li><span>${esc(r.itemCode)} · whs ${esc(r.warehouseCode)}</span><span>buy ${qty(r.suggestedQuantity)}</span></li>`), "Stock is above minimum.");

      $("creditCount").textContent = b.customersOverLimit.length;
      $("creditList").innerHTML = listItems(b.customersOverLimit.map((c) =>
        `<li><span>${esc(c.cardName)}</span><span>+${money(c.overBy)}</span></li>`), "Everyone is within limit.");
    } catch (e) {
      // Clear everything: figures from a previous company must not stay on screen.
      state.brief = null;
      ["briefDate", "agingOverdue", "lateCount", "reorderCount", "creditCount"].forEach((id) => ($(id).textContent = "—"));
      ["agingBar", "agingLegend", "lateList", "reorderList", "creditList"].forEach((id) => ($(id).innerHTML = ""));
      $("agingSub").textContent = (e instanceof TypeError || !e.message) ? "The brief could not be loaded." : e.message;
      $("briefRetry").hidden = false;
    }
  }

  $("briefRetry").addEventListener("click", loadBrief);
  document.querySelectorAll("[data-ask]").forEach((b) => b.addEventListener("click", () => ask(b.dataset.ask)));

  // ------------------------------------------------------------ quotation and order proposals
  function shipBadge(line) {
    if (line.canShipNow) return `<span class="ship now">ships now</span>`;
    if (line.fullQuantityDate) return `<span class="ship later">from ${esc(line.fullQuantityDate)}</span>`;
    return `<span class="ship short">short</span>`;
  }

  /** @param again What "Prepare it again" does once the proposal has expired. */
  function renderProposal(p, again) {
    const order = p.kind === "SalesOrder";
    const doc = order ? "sales order" : "sales quotation";
    const el = document.createElement("div");
    el.className = "proposal";
    const expires = new Date(p.expiresAt);
    el.innerHTML = `
      <div class="proposal-head">
        <div>
          <p class="eyebrow gold">${doc.toUpperCase()} · <span class="proposal-status">AWAITING YOUR CONFIRMATION</span></p>
          <h3>${esc(p.cardName)}</h3>
          <span class="sub">${esc(p.cardCode)} · ${order ? `from quotation #${esc(p.basedOn.docNum)} · deliver on ${esc(p.deliveryDate)}` : `valid until ${esc(p.validUntil)}`}</span>
        </div>
        <span class="verdict ${esc(p.creditVerdict)}">CREDIT · ${esc(p.creditVerdict).toUpperCase()}</span>
      </div>
      <div class="table-wrap"><table role="table">
        <thead role="rowgroup"><tr role="row"><th role="columnheader">ITEM</th><th role="columnheader" class="num">QTY</th><th role="columnheader" class="num">UNIT PRICE</th><th role="columnheader" class="num">TOTAL</th><th role="columnheader">STOCK</th></tr></thead>
        <tbody role="rowgroup">${p.lines.map((l) => `<tr role="row">
          <td role="cell" class="p-item">${esc(l.itemCode)} · ${esc(l.itemName)}</td>
          <td role="cell" class="num p-qty">${qty(l.quantity)}</td>
          <td role="cell" class="num p-price">${money2(l.unitPrice, l.currency)}</td>
          <td role="cell" class="num p-total">${money2(l.lineTotal, l.currency)}</td>
          <td role="cell" class="p-stock">${shipBadge(l)}</td></tr>`).join("")}</tbody>
      </table></div>
      <div class="proposal-total"><span>TOTAL BEFORE TAX</span><strong>${money2(p.total, p.currency)}</strong></div>
      ${p.creditReasons.length ? `<ul class="reasons">${p.creditReasons.map((r) => `<li>${esc(r)}</li>`).join("")}</ul>` : ""}
      <p class="proposal-target">${p.writesAllowed ? "Will be created in" : "Read-only connection to"} <b>${esc(p.target)}</b>${p.writesAllowed ? "" : ". Reconnect with “Allow creating sales quotations and orders” to create it."}</p>
      <div class="proposal-actions">
        <button class="btn-green" type="button" data-act="confirm"${p.writesAllowed ? "" : " disabled"}>Confirm and create</button>
        <button class="btn-outline" type="button" data-act="cancel">Discard</button>
      </div>
      <p class="proposal-foot">${order ? "The order has not been created yet. Stock and credit were checked again just now." : "Nothing has been created yet."} Prices from price list ${esc([...new Set(p.lines.map((l) => l.priceList))].join(", "))}. This proposal expires at ${expires.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}.</p>`;

    const actions = el.querySelector(".proposal-actions");
    const buttons = actions.querySelectorAll("[data-act]");
    const confirm = actions.querySelector("[data-act=confirm]");

    let acting = false; // disabling the clicked button drops its focus, so remember that the user was here

    const say = (message, err) => {
      el.querySelector(".proposal-done")?.remove();
      const done = document.createElement("div");
      done.className = `proposal-done${err ? " err" : ""}`;
      done.tabIndex = -1;
      done.textContent = message;
      el.appendChild(done);
      return done;
    };
    const finish = (status, message, err) => {
      clearTimeout(expiry);
      const hadFocus = acting || el.contains(document.activeElement);
      actions.remove();
      el.querySelector(".proposal-foot")?.remove();
      el.querySelector(".proposal-status").textContent = status;
      el.classList.add("closed");
      const done = say(message, err);
      if (hadFocus) done.focus({ preventScroll: true });
      return done;
    };
    const canRetry = (message) => {
      say(message, true);
      confirm.textContent = "Confirm and create";
      buttons.forEach((b) => (b.disabled = b === confirm && !p.writesAllowed));
      confirm.focus({ preventScroll: true });
      acting = false;
    };
    // Tells the model what the person decided, unless this card belongs to a conversation that was cleared.
    const history = state.history;
    const remember = (content) => { if (history === state.history) history.push({ role: "assistant", content }); };

    const created = (docNum) => {
      const done = finish("CREATED", `Created in ${p.target} as ${doc} #${docNum}.`);
      remember(`(The user confirmed the proposal. The ${doc} ${docNum} was created in SAP B1.)`);
      if (!order) offerOrder(done);
    };
    // A quotation the customer accepted becomes an order. That is a second document, so it gets its own card and Confirm.
    const offerOrder = (done) => {
      const b = document.createElement("button");
      b.type = "button";
      b.className = "btn-green";
      b.textContent = "Create sales order";
      const prepare = async () => {
        el.querySelector(".order-error")?.remove();
        b.disabled = true;
        b.textContent = "Checking stock and credit…";
        let problem = "Could not reach the server. Nothing was created.";
        try {
          const res = await fetch(`/api/actions/${encodeURIComponent(p.actionId)}/order`, { method: "POST" });
          const body = await res.json().catch(() => ({}));
          if (res.ok) {
            b.remove();
            const card = renderProposal(body, () => { card.remove(); done.appendChild(b); prepare(); });
            el.after(card);
            card.querySelector("[data-act=confirm]").focus({ preventScroll: true });
            card.scrollIntoView({ block: "nearest" });
            return;
          }
          problem = body.detail || "The order could not be prepared. Nothing was created.";
        } catch { /* the message above */ }
        finally {
          b.disabled = false;
          b.textContent = "Create sales order";
        }
        const note = document.createElement("p");
        note.className = "proposal-done err order-error";
        note.setAttribute("role", "alert");
        note.textContent = problem;
        done.after(note);
        b.focus({ preventScroll: true });
      };
      b.addEventListener("click", prepare);
      done.appendChild(b);
    };
    const expired = () => {
      if (!el.contains(actions)) return;
      finish("EXPIRED", "This proposal expired, so nothing was created. Prices and stock may have changed since.", true)
        .appendChild(lineButton("Prepare it again", again));
    };
    const expiry = setTimeout(expired, Math.max(0, expires - Date.now()));

    // It may exist in SAP, so Confirm is not offered again. The reference is in the document's remarks.
    const unknown = (detail) => finish("RESULT UNKNOWN", detail ||
      `The ${doc} may or may not have been created. Look for "ref ${p.actionId}" in its remarks in SAP before preparing another.`, true);

    // The reply to a confirmation got lost. Ask the server what happened instead of inviting a second document.
    const checkOutcome = async () => {
      try {
        const s = await getJson(`/api/actions/${encodeURIComponent(p.actionId)}`);
        if (s.created) created(s.created.docNum);
        else if (s.status === "Pending") canRetry(`The connection dropped before the result came back. Check the ${doc}s in SAP before confirming again.`);
        else if (s.status === "Unknown") unknown();
        else if (s.status === "Expired") expired();
        else if (s.status === "Cancelled") finish("DISCARDED", "Discarded. Nothing was created in SAP.");
        else unknown();
      } catch {
        canRetry(`Could not reach the server, so it is not clear whether the ${doc} was created. Check the ${doc}s in SAP before confirming again.`);
      }
    };

    buttons.forEach((btn) => btn.addEventListener("click", async () => {
      const action = btn.dataset.act;
      acting = true;
      buttons.forEach((b) => (b.disabled = true));
      el.querySelector(".proposal-done")?.remove();
      if (action === "confirm") confirm.textContent = "Creating…";
      try {
        const res = await fetch(`/api/actions/${encodeURIComponent(p.actionId)}/${action}`, { method: "POST" });
        const body = await res.json().catch(() => ({}));
        // On 502 SAP rejected the document; the proposal is still pending, so the user can retry.
        if (res.status === 502) canRetry(body.detail || `SAP rejected the ${doc}.`);
        else if (!res.ok && expires <= Date.now()) expired();
        else if (!res.ok) {
          const now = await getJson(`/api/actions/${encodeURIComponent(p.actionId)}`).catch(() => ({}));
          if (now.status === "Unknown") unknown(body.detail);
          else finish("CLOSED", body.detail || "This proposal can no longer be used.", true);
        }
        else if (action === "confirm") created(body.docNum);
        else {
          finish("DISCARDED", "Discarded. Nothing was created in SAP.");
          remember(`(The user discarded the ${doc} proposal.)`);
        }
      } catch {
        await checkOutcome();
      }
    }));
    return el;
  }

  // ------------------------------------------------------------ payment reminder
  function renderEmail(m) {
    const el = document.createElement("div");
    el.className = "proposal email";
    el.innerHTML = `
      <p class="eyebrow gold">PAYMENT REMINDER · DRAFT, NOT SENT</p>
      <h3>${esc(m.cardName)}</h3>
      <dl><dt>To</dt><dd>${m.to ? esc(m.to) : "No e-mail address in SAP for this customer"}</dd>
        <dt>Subject</dt><dd>${esc(m.subject)}</dd><dt>Tone</dt><dd>${esc(m.tone)}</dd></dl>
      <div class="email-body" tabindex="0" role="group" aria-label="E-mail text">${esc(m.body)}</div>
      <div class="proposal-actions"><button class="btn-green" type="button">Copy the e-mail</button></div>
      <p class="proposal-foot" role="status">This assistant cannot send e-mail. Copy the text, review it and send it yourself.</p>`;
    el.querySelector("button").addEventListener("click", async () => {
      const status = el.querySelector("[role=status]");
      try {
        await navigator.clipboard.writeText(`Subject: ${m.subject}\n\n${m.body}`);
        status.textContent = "Copied, with the subject on the first line.";
      } catch {
        getSelection().selectAllChildren(el.querySelector(".email-body"));
        status.textContent = "The browser did not allow copying. The text is selected: press Ctrl+C or Cmd+C.";
      }
    });
    return el;
  }

  // ------------------------------------------------------------ chat
  const thread = $("thread");
  const empty = $("empty");
  const input = $("input");
  const send = $("send");

  function addMessage(kind, html) {
    empty.remove();
    const el = document.createElement("div");
    el.className = `msg ${kind}`;
    const who = kind === "user" ? "YOU" : kind === "agent" ? "B1 AGENT" : "NOTICE";
    el.innerHTML = `<div class="who">${who}</div><div class="body">${html}</div>`;
    thread.appendChild(el);
    return el;
  }

  // ---- answers that need no language model
  const table = (head, rows) => `<div class="table-wrap"><table><thead><tr>${head.map((h) => `<th>${h}</th>`).join("")}</tr></thead><tbody>${
    rows.map((r) => `<tr>${r.map((c) => `<td>${esc(c)}</td>`).join("")}</tr>`).join("")}</tbody></table></div>`;

  const BRIEF_ANSWERS = {
    overdue: (b) => {
      const c = b.topOverdueCustomers;
      return c.length
        ? `<p><strong>Start with ${esc(c[0].cardName)}.</strong> They have the largest overdue balance: ${money(c[0].totalOverdue)}, the oldest part ${c[0].oldestDaysOverdue} days late.</p>` +
          table(["Customer", "Overdue", "Oldest"], c.map((x) => [x.cardName, money(x.totalOverdue), `${x.oldestDaysOverdue} days`]))
        : "<p>No customer has overdue invoices.</p>";
    },
    credit: (b) => b.customersOverLimit.length
      ? `<p><strong>${b.customersOverLimit.length} customer${b.customersOverLimit.length === 1 ? " is" : "s are"} over the credit limit.</strong> Exposure is the balance plus open orders.</p>` +
        table(["Customer", "Exposure", "Limit", "Over by"], b.customersOverLimit.map((x) => [x.cardName, money(x.exposure), money(x.creditLimit), money(x.overBy)]))
      : "<p>Every customer is within their credit limit.</p>",
    late: (b) => b.lateOrders
      ? `<p><strong>${b.lateOrders} sales order${b.lateOrders === 1 ? " is" : "s are"} past the due date</strong>, worth ${money(b.lateOrdersValue)}.</p>` +
        table(["Order", "Customer", "Late by"], b.lateOrderList.map((o) => [`#${o.docNum}`, o.cardName, `${o.daysOverdue} days`]))
      : "<p>No sales order is late.</p>",
    reorder: (b) => b.itemsBelowMinimum
      ? `<p><strong>${b.itemsBelowMinimum} item${b.itemsBelowMinimum === 1 ? " is" : "s are"} below minimum stock.</strong> Projected stock is in stock, minus committed, plus on order.</p>` +
        table(["Item", "Warehouse", "Projected", "Minimum", "Buy"], b.topReorders.map((r) => [`${r.itemCode} · ${r.itemName}`, r.warehouseCode, qty(r.projected), qty(r.minimumStock), qty(r.suggestedQuantity)]))
      : "<p>No item is below its minimum stock.</p>"
  };

  function answerOffline(text, topic, quota = false) {
    monitorIdle();
    if (topic && state.brief) {
      const el = addMessage("agent", BRIEF_ANSWERS[topic](state.brief) +
        `<p class="source-note">From the daily brief. ${
          quota ? "The chat has reached its usage limit for now" : "The chat model is offline here"}, so no language model was involved.</p>`);
      renderTrace(text, { fromBrief: true });
      return el;
    }
    const el = addMessage("notice", `<p>${
      quota ? "The chat has reached its usage limit for now" : "The chat model is offline on this server"}, so free questions, price checks and quotations are not available right now.${
      state.brief ? " These are answered from the daily brief:" : ""}</p>`);
    if (state.brief) {
      const list = document.createElement("div");
      list.className = "suggestions";
      OFFLINE_PROMPTS.forEach((p) => list.appendChild(askButton(p.q, p.q)));
      el.querySelector(".body").appendChild(list);
    }
    return el;
  }

  const askButton = (label, question) => lineButton(label, () => ask(question));

  function lineButton(label, onClick) {
    const b = document.createElement("button");
    b.type = "button";
    b.className = "btn-line";
    b.textContent = label;
    b.addEventListener("click", onClick);
    return b;
  }

  function showError(message, question) {
    addMessage("error", `<p>${esc(message)}</p>`).querySelector(".body").appendChild(askButton("Try again", question));
    monitorIdle();
  }

  // The server sends events as "event: name", "data: json" and a blank line.
  async function* readEvents(res) {
    const reader = res.body.pipeThrough(new TextDecoderStream()).getReader();
    let buffer = "";
    while (true) {
      const { value, done } = await reader.read();
      if (done) return;
      buffer += value;
      let end;
      while ((end = buffer.indexOf("\n\n")) >= 0) {
        const field = (name) => buffer.slice(0, end).split("\n").filter((l) => l.startsWith(name + ":")).map((l) => l.slice(name.length + 1).trimStart()).join("\n");
        const event = { type: field("event"), data: JSON.parse(field("data")) };
        buffer = buffer.slice(end + 2);
        yield event;
      }
    }
  }

  function setBusy(busy) {
    thread.setAttribute("aria-busy", busy);
    document.querySelectorAll("#send, #featuredAsk, #surprise, .thumb, .ask-link, .btn-line").forEach((b) => (b.disabled = busy));
  }

  async function ask(text, { typed = false } = {}) {
    if (state.request || !text.trim()) return;
    const request = state.request = new AbortController();
    const question = addMessage("user", esc(text));
    // Move keyboard focus along with the view, so the answer comes next for keyboard and screen reader users.
    if (!typed) { question.tabIndex = -1; question.focus({ preventScroll: true }); }
    setBusy(true);

    const topic = [...OFFLINE_PROMPTS, ...document.querySelectorAll("[data-ask]")]
      .map((p) => p.dataset ? { q: p.dataset.ask, brief: p.dataset.brief } : p).find((p) => p.q === text)?.brief;
    if (state.health?.llmConfigured === false) {
      answerOffline(text, topic);
      question.scrollIntoView({ block: "start" });
      finishRequest(typed);
      return;
    }

    state.history.push({ role: "user", content: text });
    const pending = addMessage("agent", `<span class="thinking" aria-hidden="true"><i></i><i></i><i></i></span><span class="thinking-text">Working on it…</span>`);
    const slow = setTimeout(() => (pending.querySelector(".thinking-text").textContent = "Still working. Questions that need several tools take longer."), 8000);
    question.scrollIntoView({ block: "start" });
    monitorBegin();
    const started = performance.now();

    try {
      const res = await fetch("/api/chat/stream", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ messages: state.history }),
        signal: request.signal
      });
      if (!res.ok) {
        const body = await res.json().catch(() => ({}));
        if (request.signal.aborted) return;
        pending.remove();
        state.history.pop();
        if (res.status === 503) {
          await loadHealth();
          if (request.signal.aborted) return;
          if (state.health?.llmConfigured === false) { answerOffline(text, topic); return; }
        }
        showError(res.status === 429 ? "Too many questions in the last minute. Wait a moment and try again."
          : body.detail || "The assistant could not answer that one. Nothing was changed in SAP.", text);
        return;
      }

      let body = null, failure = null, written = "", used = [];
      for await (const { type, data } of readEvents(res)) {
        if (request.signal.aborted) return;
        if (type === "tool") {
          used.push(data);
          highlightTools(used);
          monCount.textContent = `${used.length} tool call${used.length === 1 ? "" : "s"} so far`;
          if (!written) pending.querySelector(".thinking-text").textContent = "Reading the company's data…";
        } else if (type === "text") {
          written += data.text;
          clearTimeout(slow);
          pending.querySelector(".body").innerHTML = markdown(written);
        } else if (type === "done") body = data;
        else if (type === "error") { failure = data; break; }
      }
      if (request.signal.aborted) return;
      pending.remove();
      if (!body) {
        // Half an answer about money is worse than none, so it does not stay on screen.
        state.history.pop();
        highlightTools([]);
        if (failure?.reason === "quota") { answerOffline(text, topic, true); return; }
        showError("The answer stopped half way. Nothing was changed in SAP.", text);
        return;
      }

      const calls = body.toolCalls || [];
      monitorShow(calls, performance.now() - started);
      state.history.push({ role: "assistant", content: body.reply });
      const chips = calls.length
        ? `<div class="calls" role="group" aria-label="Tools used">${calls.map((c) => `<span class="call"><b>${esc(c.name)}</b> ${esc(formatArgs(c.arguments))}</span>`).join("")}</div>`
        : "";
      const el = addMessage("agent", (markdown(body.reply) || "<p>The model returned an empty answer. Try rephrasing the question.</p>") + chips);
      (body.pendingActions || []).forEach((p) => el.appendChild(renderProposal(p, () => ask(text))));
      (body.emailDrafts || []).forEach((m) => el.appendChild(renderEmail(m)));
      el.style.animation = "none"; // it takes the place of the text already on screen
      if (el.getBoundingClientRect().top > innerHeight * .6) question.scrollIntoView({ block: "start" });
      highlightTools(calls);
      renderTrace(text, body);
    } catch {
      if (request.signal.aborted) return;
      pending.remove();
      state.history.pop();
      showError("Could not reach the server. Check your connection and try again.", text);
    } finally {
      clearTimeout(slow);
      if (state.request === request) finishRequest(typed);
    }
  }

  function finishRequest(typed) {
    state.request = null;
    setBusy(false);
    if (state.customer) loadConnection();
    // Keep typing on a desktop, but don't pop up the keyboard over the answer on a phone.
    if (typed && matchMedia("(pointer: fine)").matches) input.focus({ preventScroll: true });
  }

  $("form").addEventListener("submit", (e) => {
    e.preventDefault();
    const text = input.value.trim();
    if (!text || state.request) return;
    input.value = "";
    input.style.height = "";
    ask(text, { typed: true });
  });

  input.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); $("form").requestSubmit(); }
  });
  input.addEventListener("input", () => { input.style.height = "auto"; input.style.height = `${input.scrollHeight}px`; });

  $("surprise").addEventListener("click", () => ask(state.prompts[Math.floor(Math.random() * state.prompts.length)].q));
  function resetConversation() {
    state.request?.abort();
    if (state.request) finishRequest(false);
    state.history = [];
    thread.replaceChildren(empty);
    highlightTools([]);
    resetTrace();
    monitorIdle();
  }
  $("reset").addEventListener("click", resetConversation);

  // ------------------------------------------------------------ boot
  if (matchMedia("(max-width: 980px)").matches) $("toolsBox").open = false;
  setPrompts(PROMPTS);
  onScroll();
  loadHealth();
  loadConnection();
  loadTools();
  loadBrief();
})();
