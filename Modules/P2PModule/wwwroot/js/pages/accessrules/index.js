/**
 * Access rules editor: lists (reorder, rename, create, delete, on/off; admin list pinned first) and the rules of a
 * chosen list (conditions from the installed providers, allow / deny / pass per interaction, comment, hit counters). Saves the whole set.
 */
(function () {
    const SCRIPT_ID = "p2p-access-rules";
    const WRAPPER_ID = "p2p-access-rules-wrapper";
    const BASE = "/P2P/AccessRules/";
    window.ModuleRegistry = window.ModuleRegistry || {};

    const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

    window.ModuleRegistry[SCRIPT_ID] = {
        root: null,
        data: null,          // server data: document, hits, conditions, interactions, values, tags, probationDefaults
        doc: null,           // working copy of the lists
        listId: null,        // list shown in the Rules tab
        dirty: false,

        init: function (el) {
            this.root = el || document.getElementById(WRAPPER_ID);
            if (!this.root) return;
            const root = this.root;
            root.querySelectorAll('.ar-tab').forEach(b => b.onclick = () => this.tab(b.dataset.tab));
            root.querySelector('#arSave').onclick = () => this.save();
            root.querySelector('#arReload').onclick = () => { if (!this.dirty || confirm('Drop the unsaved changes?')) this.load(); };
            root.querySelector('#arAddList').onclick = () => this.addList();
            root.querySelector('#arAddRule').onclick = () => this.addRule();
            root.querySelector('#arRenumber').onclick = () => this.renumber();
            root.querySelector('#arListPick').onchange = (e) => { this.listId = e.target.value; this.renderRules(); };
            root.querySelector('#arTest').onclick = () => this.test();
            root.querySelector('#arTestNode').onkeydown = (e) => { if (e.key === 'Enter') { e.preventDefault(); this.test(); } };
            this.load();
        },

        // ------------------------------------------------------------ data

        load: function () {
            fetch(BASE + 'Data', { headers: { 'X-Requested-With': 'XMLHttpRequest' }, cache: 'no-store' })
                .then(r => r.json())
                .then(d => {
                    this.data = d;
                    this.data.conditionMap = {};
                    (d.conditions || []).forEach(c => this.data.conditionMap[c.kind] = c);
                    this.doc = JSON.parse(JSON.stringify(d.document));
                    tagList(d.tags);
                    if (!this.listId || !this.doc.lists.some(l => l.id === this.listId))
                        this.listId = (this.doc.lists.find(l => l.id !== d.adminListId) || this.doc.lists[0] || {}).id;
                    this.setDirty(false);
                    this.renderLists();
                    this.renderRules();
                })
                .catch(err => { console.error(`[${SCRIPT_ID}]`, err); alert('Could not load the access lists.'); });
        },

        save: function () {
            const token = this.root.querySelector('input[name="__RequestVerificationToken"]')?.value;
            fetch(BASE + 'Save', {
                method: 'POST',
                body: JSON.stringify(this.doc),
                headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token || '', 'X-Requested-With': 'XMLHttpRequest' }
            })
                .then(r => r.json())
                .then(d => {
                    if (!d.success) { alert(d.message || 'Not saved.'); return; }
                    this.load();
                })
                .catch(err => { console.error(`[${SCRIPT_ID}]`, err); alert('Saving failed.'); });
        },

        setDirty: function (on) {
            this.dirty = on;
            this.root.querySelector('#arDirty').classList.toggle('is-hidden', !on);
        },

        changed: function () { this.setDirty(true); },

        tab: function (name) {
            this.root.querySelectorAll('.ar-tab').forEach(b => b.classList.toggle('on', b.dataset.tab === name));
            this.root.querySelector('#ar-tab-lists').classList.toggle('is-hidden', name !== 'lists');
            this.root.querySelector('#ar-tab-rules').classList.toggle('is-hidden', name !== 'rules');
            if (name === 'rules') this.renderRules();
        },

        isAdmin: function (list) { return list && list.id === this.data.adminListId; },
        currentList: function () { return this.doc.lists.find(l => l.id === this.listId); },

        // ------------------------------------------------------------ lists tab

        renderLists: function () {
            const tbody = this.root.querySelector('#arLists');
            const lists = this.doc.lists;
            tbody.innerHTML = lists.map((l, i) => {
                const admin = this.isAdmin(l);
                return `<tr data-i="${i}">
                    <td>${i + 1}</td>
                    <td><input type="text" class="ar-list-name" value="${esc(l.name)}" /> ${admin ? '<span class="badge" title="Always checked first; managed by the Admin Overrides page too">admin, first</span>' : ''}</td>
                    <td><input type="checkbox" class="ar-list-on" ${l.enabled ? 'checked' : ''} /></td>
                    <td>${l.rules.length}</td>
                    <td class="nowrap">
                        <button type="button" class="icon-btn ar-list-up" title="Move up" ${admin || i <= 1 ? 'disabled' : ''}><i class="fa-solid fa-arrow-up"></i></button>
                        <button type="button" class="icon-btn ar-list-down" title="Move down" ${admin || i === lists.length - 1 ? 'disabled' : ''}><i class="fa-solid fa-arrow-down"></i></button>
                        <button type="button" class="btn ar-list-edit"><i class="fa-solid fa-pen"></i> Rules</button>
                        <button type="button" class="icon-btn bad ar-list-del" title="Delete list" ${admin ? 'disabled' : ''}><i class="fa-solid fa-trash-can"></i></button>
                    </td></tr>`;
            }).join('');

            tbody.querySelectorAll('tr').forEach(tr => {
                const i = +tr.dataset.i, list = lists[i];
                tr.querySelector('.ar-list-name').oninput = (e) => { list.name = e.target.value; this.changed(); this.fillListPick(); };
                tr.querySelector('.ar-list-on').onchange = (e) => { list.enabled = e.target.checked; this.changed(); };
                tr.querySelector('.ar-list-up').onclick = () => { [lists[i - 1], lists[i]] = [lists[i], lists[i - 1]]; this.changed(); this.renderLists(); };
                tr.querySelector('.ar-list-down').onclick = () => { [lists[i + 1], lists[i]] = [lists[i], lists[i + 1]]; this.changed(); this.renderLists(); };
                tr.querySelector('.ar-list-edit').onclick = () => { this.listId = list.id; this.tab('rules'); };
                tr.querySelector('.ar-list-del').onclick = () => {
                    if (!confirm(`Delete the list "${list.name}" and its ${list.rules.length} rule(s)?`)) return;
                    lists.splice(i, 1);
                    if (this.listId === list.id) this.listId = (lists[1] || lists[0] || {}).id;
                    this.changed(); this.renderLists(); this.renderRules();
                };
            });
            this.fillListPick();
        },

        addList: function () {
            let n = 1, id;
            do { id = 'list' + n++; } while (this.doc.lists.some(l => l.id === id));
            this.doc.lists.push({ id, name: 'New list', enabled: true, rules: [] });
            this.listId = id;
            this.changed();
            this.renderLists();
        },

        fillListPick: function () {
            const pick = this.root.querySelector('#arListPick');
            pick.innerHTML = this.doc.lists.map(l => `<option value="${esc(l.id)}" ${l.id === this.listId ? 'selected' : ''}>${esc(l.name)}${l.enabled ? '' : ' (off)'}</option>`).join('');
        },

        // ------------------------------------------------------------ rules tab

        renderRules: function () {
            this.fillListPick();
            const tbody = this.root.querySelector('#arRules');
            const list = this.currentList();
            if (!list) { tbody.innerHTML = '<tr><td colspan="11" class="aux">No list.</td></tr>'; return; }
            if (list.rules.length === 0) { tbody.innerHTML = '<tr><td colspan="11" class="aux">No rules in this list yet.</td></tr>'; return; }
            tbody.innerHTML = list.rules.map((r, i) => this.ruleRow(list, r, i)).join('');
            tbody.querySelectorAll('tr[data-i]').forEach(tr => this.bindRule(list, tr));
        },

        missing: function (rule) {
            const out = [];
            rule.match.forEach(c => { if (!this.data.conditionMap[c.kind]) out.push(`condition '${c.kind}'`); });
            if (rule.match.length === 0) out.push('a condition (use "Any node" for a catch-all)');
            return out;
        },

        ruleRow: function (list, r, i) {
            const missing = this.missing(r);
            const hit = (this.data.hits || {})[`${list.id}#${r.seq}`];
            const conds = r.match.map((c, ci) => this.conditionHtml(c, ci)).join('');
            const pd = this.data.probationDefaults || {};
            const a = r.actionArgs || {};
            r.interactions = r.interactions || {};
            const cells = (this.data.interactions || []).map(it => {
                const v = r.interactions[it.key] || 'pass';
                const opts = ['pass', 'allow', 'deny'].concat(it.key === 'connect' ? ['probation'] : []);
                if (!opts.includes(v)) opts.push(v);
                const cls = v === 'allow' ? 'ok' : v === 'deny' ? 'bad' : v === 'probation' ? 'warn' : '';
                let html = `<select class="ar-int ${cls}" data-k="${it.key}" title="${esc(it.help)}">${opts.map(o =>
                    `<option value="${esc(o)}" ${o === v ? 'selected' : ''}>${o === 'pass' ? '– pass' : esc(o)}${['pass', 'allow', 'deny', 'probation'].includes(o) ? '' : ' (unknown)'}</option>`).join('')}</select>`;
                if (it.key === 'connect' && v === 'probation') html += `
                    <div class="aux">attempts / 10 pts <input type="number" class="ar-pa" data-k="attemptsPer10" value="${esc(a.attemptsPer10 ?? '')}" placeholder="${esc(pd.attemptsPer10)}" step="0.5" style="width:4.5em" /></div>
                    <div class="aux">min. gap, s <input type="number" class="ar-pa" data-k="minIntervalSeconds" value="${esc(a.minIntervalSeconds ?? '')}" placeholder="${esc(pd.minIntervalSeconds)}" style="width:4.5em" /></div>
                    <div class="aux">reset, min <input type="number" class="ar-pa" data-k="resetMinutes" value="${esc(a.resetMinutes ?? '')}" placeholder="${esc(pd.resetMinutes)}" style="width:4.5em" /></div>
                    <div class="aux">floor <input type="number" class="ar-pa" data-k="floor" value="${esc(a.floor ?? '')}" placeholder="0" style="width:4.5em" /></div>`;
                return `<td>${html}</td>`;
            }).join('');
            return `<tr data-i="${i}" ${missing.length || !r.enabled ? 'style="opacity:.55"' : ''}>
                <td><input type="number" class="ar-seq" value="${r.seq}" style="width:4.5em" /></td>
                <td><input type="checkbox" class="ar-on" ${r.enabled ? 'checked' : ''} /></td>
                <td>${conds}
                    <button type="button" class="btn ar-cond-add" style="margin-top:.3em"><i class="fa-solid fa-plus"></i> condition</button>
                    ${missing.length ? `<div class="badge warn" title="This rule is skipped, never matched">skipped: ${esc(missing.join(', '))} not installed or missing</div>` : ''}
                    <div class="nowrap" style="margin-top:.3em">
                        <button type="button" class="btn ar-all" data-v="allow" title="Set every interaction to allow">all allow</button>
                        <button type="button" class="btn ar-all" data-v="deny" title="Set every interaction to deny">all deny</button>
                        <button type="button" class="btn ar-all" data-v="pass" title="Set every interaction to pass">all pass</button>
                    </div></td>
                ${cells}
                <td><input type="text" class="ar-comment" value="${esc(r.comment)}" /></td>
                <td class="nowrap aux">${hit ? `${hit.hits}<br/><span title="last hit (UTC)">${esc((hit.lastUtc || '').replace('T', ' ').slice(0, 19))}</span>` : '0'}</td>
                <td class="nowrap">
                    <button type="button" class="icon-btn ar-up" title="Move up (swaps numbers)" ${i === 0 ? 'disabled' : ''}><i class="fa-solid fa-arrow-up"></i></button>
                    <button type="button" class="icon-btn ar-down" title="Move down (swaps numbers)"><i class="fa-solid fa-arrow-down"></i></button>
                    <button type="button" class="icon-btn bad ar-del" title="Delete rule"><i class="fa-solid fa-trash-can"></i></button>
                </td></tr>`;
        },

        conditionHtml: function (c, ci) {
            const known = this.data.conditionMap[c.kind];
            const kinds = (this.data.conditions || []).map(k => `<option value="${esc(k.kind)}" ${k.kind === c.kind ? 'selected' : ''}>${esc(k.displayName)}</option>`);
            if (!known) kinds.unshift(`<option value="${esc(c.kind)}" selected>${esc(c.kind)} (not installed)</option>`);
            let args;
            if (known) {
                args = known.args.map(a => {
                    const v = (c.args || {})[a.name] ?? '';
                    if (a.type === 'choice' && a.choices) {
                        return `<select class="ar-arg" data-a="${esc(a.name)}" title="${esc(a.label)}"><option value=""></option>${a.choices.map(ch => `<option ${ch === v ? 'selected' : ''}>${esc(ch)}</option>`).join('')}</select>`;
                    }
                    const list = a.name === 'tags' ? ` list="arTagList"` : '';
                    return `<input type="${a.type === 'number' ? 'number' : 'text'}" class="ar-arg" data-a="${esc(a.name)}" value="${esc(v)}" placeholder="${esc(a.placeholder || a.label)}" title="${esc(a.label)}" style="width:${a.type === 'number' ? '5.5em' : '11em'}"${list} />`;
                }).join(' ');
            } else {
                args = `<span class="mono aux" title="Kept as is">${esc(JSON.stringify(c.args || {}))}</span>`;
            }
            return `<div class="nowrap ar-cond" data-ci="${ci}" style="margin-bottom:.25em">
                <select class="ar-kind">${kinds.join('')}</select> ${args}
                <button type="button" class="icon-btn bad ar-cond-del" title="Remove condition"><i class="fa-solid fa-xmark"></i></button></div>`;
        },

        bindRule: function (list, tr) {
            const i = +tr.dataset.i, r = list.rules[i];
            tr.querySelector('.ar-seq').onchange = (e) => {
                const v = parseInt(e.target.value, 10);
                if (isNaN(v)) { e.target.value = r.seq; return; }
                if (list.rules.some(o => o !== r && o.seq === v)) { alert(`Number ${v} is already used in this list.`); e.target.value = r.seq; return; }
                r.seq = v; list.rules.sort((a, b) => a.seq - b.seq); this.changed(); this.renderRules();
            };
            tr.querySelector('.ar-on').onchange = (e) => { r.enabled = e.target.checked; this.changed(); this.renderRules(); };
            tr.querySelector('.ar-comment').oninput = (e) => { r.comment = e.target.value; this.changed(); };
            tr.querySelectorAll('.ar-int').forEach(sel => sel.onchange = () => {
                if (sel.value === 'pass') delete r.interactions[sel.dataset.k]; else r.interactions[sel.dataset.k] = sel.value;
                this.changed(); this.renderRules();
            });
            tr.querySelectorAll('.ar-all').forEach(btn => btn.onclick = () => {
                r.interactions = {};
                if (btn.dataset.v !== 'pass') (this.data.interactions || []).forEach(it => r.interactions[it.key] = btn.dataset.v);
                this.changed(); this.renderRules();
            });
            tr.querySelectorAll('.ar-pa').forEach(inp => inp.oninput = () => {
                r.actionArgs = r.actionArgs || {};
                if (inp.value === '') delete r.actionArgs[inp.dataset.k]; else r.actionArgs[inp.dataset.k] = inp.value;
                this.changed();
            });
            tr.querySelector('.ar-cond-add').onclick = () => { r.match.push({ kind: 'rating', args: {} }); this.changed(); this.renderRules(); };
            tr.querySelectorAll('.ar-cond').forEach(div => {
                const c = r.match[+div.dataset.ci];
                div.querySelector('.ar-kind').onchange = (e) => { c.kind = e.target.value; c.args = {}; this.changed(); this.renderRules(); };
                div.querySelectorAll('.ar-arg').forEach(inp => inp.oninput = inp.onchange = () => {
                    c.args = c.args || {};
                    if (inp.value === '') delete c.args[inp.dataset.a]; else c.args[inp.dataset.a] = inp.value;
                    this.changed();
                });
                div.querySelector('.ar-cond-del').onclick = () => { r.match.splice(+div.dataset.ci, 1); this.changed(); this.renderRules(); };
            });
            const swap = (j) => {
                const o = list.rules[j];
                if (!o) return;
                [o.seq, r.seq] = [r.seq, o.seq];
                list.rules.sort((a, b) => a.seq - b.seq);
                this.changed(); this.renderRules();
            };
            tr.querySelector('.ar-up').onclick = () => swap(i - 1);
            tr.querySelector('.ar-down').onclick = () => swap(i + 1);
            tr.querySelector('.ar-del').onclick = () => {
                if (!confirm(`Delete rule ${r.seq}?`)) return;
                list.rules.splice(i, 1); this.changed(); this.renderRules();
            };
        },

        addRule: function () {
            const list = this.currentList();
            if (!list) return;
            const seq = list.rules.length ? Math.max(...list.rules.map(r => r.seq)) + 10 : 10;
            list.rules.push({ seq, enabled: true, comment: '', match: [{ kind: 'any', args: {} }], interactions: {}, actionArgs: {} });
            this.changed();
            this.renderRules();
        },

        renumber: function () {
            const list = this.currentList();
            if (!list) return;
            list.rules.forEach((r, i) => r.seq = (i + 1) * 10);
            this.changed();
            this.renderRules();
        },

        // ------------------------------------------------------------ test

        test: function () {
            const nodeId = this.root.querySelector('#arTestNode').value.trim();
            const out = this.root.querySelector('#arTestOut');
            if (!nodeId) return;
            if (this.dirty) out.innerHTML = '<div class="aux">Testing the saved lists (you have unsaved changes).</div>';
            const body = new URLSearchParams({ nodeId });
            const token = this.root.querySelector('input[name="__RequestVerificationToken"]')?.value;
            if (token) body.append('__RequestVerificationToken', token);
            fetch(BASE + 'Test', { method: 'POST', body, headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'X-Requested-With': 'XMLHttpRequest' } })
                .then(r => r.json())
                .then(d => {
                    if (!d.success) { out.innerHTML = `<div class="badge bad">${esc(d.message)}</div>`; return; }
                    const f = d.facts || {};
                    let html = `<div class="aux">rating <b>${esc(f.rating)}</b>, certainty ${esc(f.certainty)}, tags: ${esc((f.tags || []).join(', ') || 'none')}, roles: ${esc((f.roles || []).join(', ') || 'none')}</div>`;
                    html += '<table class="t"><thead><tr><th>Purpose</th><th>Result</th><th>Decided by</th><th>Rules looked at</th></tr></thead><tbody>';
                    d.results.forEach(x => {
                        const cls = x.allowed ? 'ok' : (x.action === 'Probation' ? 'warn' : 'bad');
                        html += `<tr><td>${esc(x.purpose)}</td><td><span class="badge ${cls}">${x.allowed ? 'yes' : 'no'}</span> ${esc(x.action)}</td><td>${esc(x.reason)}</td>
                            <td class="aux">${x.trace.map(t => `${esc(t.list)}${t.seq ? ' #' + t.seq : ''}: ${esc(t.outcome)}`).join('<br/>')}</td></tr>`;
                    });
                    out.innerHTML += html + '</tbody></table>';
                })
                .catch(err => console.error(`[${SCRIPT_ID}]`, err));
        },

        dispose: function () { }
    };

    // Tag suggestions for tag conditions
    function tagList(tags) {
        let dl = document.getElementById('arTagList');
        if (!dl) { dl = document.createElement('datalist'); dl.id = 'arTagList'; document.body.appendChild(dl); }
        dl.innerHTML = (tags || []).map(t => `<option value="${esc(t)}">`).join('');
    }

    const hook = document.querySelector(`[data-script-id="${SCRIPT_ID}"]`);
    if (hook) window.ModuleRegistry[SCRIPT_ID].init(hook);
})();
