/**
 * Admin overrides: big buttons per node (whitelist / blacklist / suspicious / clear), own tags, cut or forget a node.
 */
(function () {
    const SCRIPT_ID = "p2p-admin-overrides";
    const WRAPPER_ID = "p2p-admin-overrides-wrapper";
    const BASE = "/P2P/AdminOverrides/";
    window.ModuleRegistry = window.ModuleRegistry || {};

    window.ModuleRegistry[SCRIPT_ID] = {
        root: null,

        init: function (el) {
            this.root = el || document.getElementById(WRAPPER_ID);
            if (!this.root) return;
            const root = this.root;
            const self = this;

            root.querySelectorAll('.ao-btn').forEach(btn => {
                btn.onclick = (e) => {
                    e.preventDefault();
                    const nodeId = btn.dataset.free ? root.querySelector('#aoNewNode').value.trim() : btn.closest('.ao-row')?.dataset.nodeId;
                    if (!nodeId) { alert("Type a node ID first."); return; }
                    const kind = btn.dataset.kind;
                    if (kind === 'blacklist' && !btn.classList.contains('on') && !confirm(`Blacklist ${nodeId}? It is refused and its connection is cut.`)) return;
                    self.post('Button', { nodeId, kind });
                };
            });

            root.querySelectorAll('.ao-untag').forEach(a => {
                a.onclick = (e) => {
                    e.preventDefault();
                    self.post('Tag', { nodeId: a.closest('.ao-row').dataset.nodeId, tag: a.dataset.tag, on: false });
                };
            });

            root.querySelectorAll('.ao-tag-input').forEach(inp => {
                inp.onkeydown = (e) => {
                    if (e.key !== 'Enter') return;
                    e.preventDefault();
                    const tag = inp.value.trim();
                    if (tag) self.post('Tag', { nodeId: inp.closest('.ao-row').dataset.nodeId, tag, on: true });
                };
            });

            root.querySelectorAll('.ao-act').forEach(btn => {
                btn.onclick = (e) => {
                    e.preventDefault();
                    const nodeId = btn.closest('.ao-row').dataset.nodeId;
                    const act = btn.dataset.act;
                    if (act === 'Wipe' && !confirm(`Forget ${nodeId} completely (memory and every day of history)?`)) return;
                    self.post(act, { nodeId }, true);
                };
            });

            const filter = root.querySelector('#aoFilter');
            if (filter) {
                filter.oninput = () => {
                    const q = filter.value.trim().toLowerCase();
                    root.querySelectorAll('.ao-row').forEach(r => r.classList.toggle('is-hidden', q !== '' && !r.dataset.search.includes(q)));
                };
            }
        },

        post: function (action, payload, showMessage) {
            const body = new URLSearchParams();
            Object.keys(payload).forEach(k => body.append(k, payload[k]));
            const token = this.root.querySelector('input[name="__RequestVerificationToken"]')?.value;
            if (token) body.append('__RequestVerificationToken', token);
            fetch(BASE + action, {
                method: 'POST',
                body,
                headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'X-Requested-With': 'XMLHttpRequest' }
            })
                .then(r => r.json())
                .then(data => {
                    if (!data.success || showMessage) { if (data.message) alert(data.message); }
                    this.refresh();
                })
                .catch(err => console.error(`[${SCRIPT_ID}]`, err));
        },

        refresh: function () {
            const filter = this.root.querySelector('#aoFilter')?.value || '';
            fetch(BASE + 'Index', { headers: { 'X-Requested-With': 'XMLHttpRequest' } })
                .then(r => r.text())
                .then(html => {
                    const fresh = new DOMParser().parseFromString(html, 'text/html').getElementById(WRAPPER_ID);
                    if (!fresh) return;
                    this.root.innerHTML = fresh.innerHTML;
                    this.init(this.root);
                    const f = this.root.querySelector('#aoFilter');
                    if (f && filter) { f.value = filter; f.oninput(); }
                });
        },

        dispose: function () { }
    };

    const hook = document.querySelector(`[data-script-id="${SCRIPT_ID}"]`);
    if (hook) window.ModuleRegistry[SCRIPT_ID].init(hook);
})();
