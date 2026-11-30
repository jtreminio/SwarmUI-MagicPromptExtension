'use strict';

function mpInspectorElement(tag, cls, text) {
    const element = document.createElement(tag);
    if (cls) element.className = cls;
    if (text !== undefined) element.textContent = text;
    return element;
}

function mpInspectorOutline(outline, pieces, value, active, line, select) {
    const parents = [];
    const compact = text => text.replace(/\s+/g, ' ').trim();
    for (let index = 0; index < pieces.length; index++) {
        const piece = pieces[index];
        parents.length = piece.depth;
        const parent = parents.at(-1) || outline;
        const isText = piece.name === 'Text';
        const next = pieces[index + 1];
        const hasChildren = next && next.depth > piece.depth;
        const leafText = hasChildren && next.name === 'Text' && !(pieces[index + 2]?.depth > piece.depth);
        const header = isText ? '' : value.slice(piece.start + 1, piece.body);
        let label = isText ? compact(value.slice(piece.start, Math.min(piece.end, piece.start + 96))) : header.replace(/:$/, '') || piece.name;
        if (piece.name === 'setvar') {
            const name = /^setvar\[([^,\]]+)/i.exec(header)?.[1];
            if (name) label = 'setvar ' + name;
        }
        if (leafText) {
            const body = compact(value.slice(next.start, Math.min(next.end, next.start + 80)));
            label += (piece.name === 'setvar' ? ' = ' : ' · ') + body;
        }
        if (label.length > 86) label = label.slice(0, 85) + '…';
        const branch = hasChildren && (piece.start === active?.opener || !leafText || next.end - next.start > 64);
        const row = mpInspectorElement('div', 'mp-inspector-row');
        const button = mpInspectorElement('button', 'mp-piece', label);
        button.type = 'button';
        button.title = 'Select source at line ' + line(piece.start);
        button.onclick = () => select(piece);
        const first = line(piece.start);
        const last = line(piece.end - 1);
        row.append(button, mpInspectorElement('small', '', first === last ? `L${first}` : `L${first}–${last}`));
        if (piece.start === active?.opener) row.classList.add('mp-boundary-row');
        parent.append(row);
        if (branch) {
            const children = mpInspectorElement('div', 'mp-children');
            children.hidden = !(active && piece.start <= active.opener && active.opener < piece.end);
            const toggle = mpInspectorElement('button', 'mp-disclosure');
            toggle.type = 'button';
            toggle.setAttribute('aria-label', 'Show children of ' + label);
            function sync() {
                toggle.textContent = children.hidden ? '▸' : '▾';
                toggle.setAttribute('aria-expanded', String(!children.hidden));
            }
            toggle.onclick = () => { children.hidden = !children.hidden; sync(); };
            sync();
            row.prepend(toggle);
            parent.append(children);
            parents.push(children);
        }
        else if (leafText) index++;
    }
}

function mpShowInspector(opener) {
    const modal = document.createElement('div');
    modal.className = 'modal mp-inspector';
    modal.tabIndex = -1;
    modal.setAttribute('aria-labelledby', 'mpInspectorTitle');
    modal.innerHTML = `<div class="modal-dialog modal-xl modal-dialog-centered"><div class="modal-content">
        <div class="modal-header"><h5 class="modal-title" id="mpInspectorTitle">Prompt inspector</h5>
        <button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close inspector"></button></div>
        <div class="modal-body">
          <div class="mp-inspector-editor"><div class="mp-editor-heading"><label for="mpInspectorSource">Raw prompt</label><span class="mp-marker-label"></span></div>
            <div class="mp-source-wrap"><pre class="mp-source-mirror" aria-hidden="true"></pre><textarea id="mpInspectorSource" spellcheck="false" placeholder="Paste a SwarmUI prompt"></textarea></div></div>
          <section aria-label="Inspection results"><p role="status" aria-live="polite"></p>
            <div class="mp-inspector-issues"></div><h6>Tag structure</h6>
            <div class="mp-inspector-outline"></div></section>
        </div></div></div>`;
    document.body.append(modal);
    const source = modal.querySelector('textarea');
    const mirror = modal.querySelector('pre');
    const marker = modal.querySelector('.mp-marker-label');
    const status = modal.querySelector('[role=status]');
    const issues = modal.querySelector('.mp-inspector-issues');
    const outline = modal.querySelector('.mp-inspector-outline');
    source.value = (document.getElementById('alt_prompt_textbox') || document.getElementById('input_prompt'))?.value || '';
    let revision = 0;
    let timer;
    let reveal = true;
    function align() {
        mirror.style.width = source.clientWidth + 'px';
        mirror.style.height = source.clientHeight + 'px';
        mirror.scrollTop = source.scrollTop;
        mirror.scrollLeft = source.scrollLeft;
    }
    const observer = new ResizeObserver(align);
    observer.observe(source);
    source.addEventListener('scroll', align);
    source.addEventListener('paste', () => { reveal = true; });

    function render(value, result) {
        const lineStarts = [0];
        for (let i = 0; i < value.length; i++) if (value[i] === '\n') lineStarts.push(i + 1);
        function line(offset) {
            let lo = 0, hi = lineStarts.length;
            while (lo + 1 < hi) {
                const mid = Math.floor((lo + hi) / 2);
                if (lineStarts[mid] > offset) hi = mid;
                else lo = mid;
            }
            return lo + 1;
        }
        const location = offset => `Line ${line(offset)}, column ${offset - lineStarts[line(offset) - 1] + 1}`;
        let active = result.issues.find(issue => issue.opener !== undefined);
        function paint(ranges, caption, scroll) {
            mirror.replaceChildren();
            let cursor = 0;
            for (const range of ranges) {
                mirror.append(value.slice(cursor, range.start));
                mirror.append(mpInspectorElement('mark', range.style, value.slice(range.start, range.end)));
                cursor = range.end;
            }
            mirror.append(value.slice(cursor) + '\n');
            marker.textContent = caption;
            align();
            const mark = mirror.querySelector('mark:last-of-type');
            if (scroll && mark) {
                const scrollOffset = mark.getBoundingClientRect().top - mirror.getBoundingClientRect().top;
                source.scrollTop += scrollOffset - source.clientHeight * .32;
                align();
            }
        }
        function boundary(issue, scroll) {
            paint([{ start: issue.opener, end: issue.body, style: 'mp-open-mark' }, { ...issue, style: 'mp-close-mark' }],
                'mpprompt ends here · L' + line(issue.start), scroll);
        }
        function select(range) {
            source.focus({ preventScroll: true });
            source.setSelectionRange(range.start, range.end);
            if (range.opener !== undefined) boundary(range, true);
            else paint([{ ...range, style: 'mp-range-mark' }], 'Selection · L' + line(range.start), true);
        }
        function action(label, handler, cls = '') {
            const button = mpInspectorElement('button', cls, label);
            button.type = 'button';
            button.onclick = handler;
            return button;
        }
        function showIssues(preview) {
            issues.replaceChildren();
            for (const issue of result.issues) {
                const card = mpInspectorElement('div', 'mp-issue');
                issues.append(card);
                const navigate = () => {
                    select(issue);
                    if (issue.opener !== undefined) {
                        active = issue;
                        showOutline();
                    }
                    if (preview) showIssues();
                };
                card.append(action(location(issue.start) + ' · ' + issue.message, navigate, 'mp-issue-link'));
                if (issue.opener === undefined) continue;
                const close = issue.related;
                const section = /^\s*([A-Z][A-Z 0-9_/-]{1,40}):/.exec(value.slice(lineStarts[line(issue.start) - 1], issue.start))?.[1];
                const rest = value.slice(issue.end, close?.start ?? issue.end);
                const headings = [...new Set(Array.from(rest.matchAll(/^([A-Z][A-Z 0-9_/-]{1,40}):/gm), match => match[1]))];
                const context = section ? 'The rest of ' + section : 'The text after this bracket';
                const message = headings.length ? context + ' and ' + headings.join(', ') + ' fall outside this request.'
                    : context + ' falls outside this request.';
                card.append(mpInspectorElement('p', '', message));
                if (!close) {
                    card.append(mpInspectorElement('p', '', 'Use ></mpprompt> at the intended end to include literal references.'));
                    continue;
                }
                card.append(mpInspectorElement('small', '', 'Related · standalone > on line ' + line(close.start)));
                if (issue !== preview) {
                    card.append(action('Preview fix', () => {
                        active = issue;
                        showOutline();
                        paint([{ start: issue.start, end: close.start, style: 'mp-restored-mark' }],
                            'Highlighted text will join this request', true);
                        showIssues(issue);
                        issues.querySelector('.mp-apply')?.focus({ preventScroll: true });
                    }, 'basic-button mp-preview'));
                }
                else {
                    card.append(mpInspectorElement('code', 'mp-fix-change', `Line ${line(close.start)}   >  →  ></mpprompt>`));
                    card.append(action('Apply to scratch prompt', () => {
                        if (source.value !== value) return;
                        source.setRangeText('</mpprompt>', close.end, close.end, 'end');
                        source.focus();
                        source.dispatchEvent(new Event('input'));
                    }, 'basic-button mp-apply'), action('Cancel', () => {
                        boundary(issue, true);
                        showIssues();
                        issues.querySelector('.mp-preview')?.focus();
                    }, 'basic-button'));
                }
            }
        }
        function showOutline() {
            outline.replaceChildren();
            mpInspectorOutline(outline, result.pieces, value, active, line, range => {
                showIssues();
                select(range);
            });
        }
        const count = result.issues.length;
        status.textContent = count ? `${count} structural issue${count === 1 ? '' : 's'}` : 'No structural issues found';
        showIssues();
        showOutline();
        if (active) boundary(active, reveal);
        reveal = false;
    }
    function update() {
        const current = ++revision;
        const value = source.value;
        clearTimeout(timer);
        issues.replaceChildren();
        outline.replaceChildren();
        mirror.replaceChildren();
        marker.textContent = '';
        status.textContent = value.trim() ? 'Checking structure…' : 'Paste a prompt to inspect its tags.';
        if (!value.trim()) return;
        timer = setTimeout(async () => {
            try {
                const result = await mpRequest('InspectMagicPrompt', { prompt: value });
                if (revision === current) render(value, result);
            }
            catch (error) {
                if (revision === current) status.textContent = `Inspection failed. ${error.message}`;
            }
        }, 250);
    }
    const controller = new bootstrap.Modal(modal);
    source.addEventListener('input', update);
    modal.addEventListener('shown.bs.modal', () => source.focus());
    modal.addEventListener('hidden.bs.modal', () => {
        revision++;
        observer.disconnect();
        clearTimeout(timer);
        controller.dispose();
        modal.remove();
        opener?.focus();
    }, { once: true });
    controller.show();
    update();
}
