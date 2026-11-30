async page => {
    await page.reload();
    const launch = page.getByRole('button', { name: 'Inspect prompt' });
    const source = page.getByLabel('Raw prompt');
    // Backend range generation is covered by PromptInspectorChecks. Delay the first response
    // to verify that editing cannot restore a stale report.
    await page.evaluate(() => {
        const request = window.mpRequest;
        window.mpRequest = async (route, payload) => {
            if (route !== 'InspectMagicPrompt') return request(route, payload);
            if (payload.prompt === 'Current prompt') await new Promise(resolve => setTimeout(resolve, 850));
            if (payload.prompt === '😀\n<var:x') return {
                pieces: [{ name: 'var', start: 3, body: 8, end: 9, depth: 0 }],
                issues: [{ start: 3, end: 8, message: 'Missing closing > for <var>.' }]
            };
            return { pieces: [], issues: [] };
        };
    });
    for (const width of [1440, 390]) {
        await page.setViewportSize({ width, height: 850 });
        await launch.click();
        if (await source.inputValue() !== 'Current prompt') throw new Error('Missing Generate prompt');
        await page.waitForTimeout(300);
        await source.fill('😀\n<var:x');
        const issue = page.getByRole('button', { name: /Line 2, column 1.*Missing closing/ });
        await issue.click();
        if (await source.evaluate(el => el.value.slice(el.selectionStart, el.selectionEnd)) !== '<var:') throw new Error('Wrong source selection');
        await page.waitForTimeout(900);
        if (!await issue.isVisible()) throw new Error('Stale report');
        await page.locator('.mp-inspector-outline button').click();
        if (await source.evaluate(el => el.value.slice(el.selectionStart, el.selectionEnd)) !== '<var:x') throw new Error('Wrong piece selected');
        if (await page.locator('.mp-inspector .modal-body').evaluate(el => el.scrollWidth > el.clientWidth)) throw new Error('Horizontal overflow');
        await page.keyboard.press('Escape');
        await launch.waitFor();
        if (await page.locator('#alt_prompt_textbox').inputValue() !== 'Current prompt') throw new Error('Generate prompt changed');
    }
    const sample = '<setvar[duration,false]:15>\n' + 'reference text\n'.repeat(60)
        + '<mpprompt[Scene]:\nHARD CONSTRAINTS: Keep <Subject 1> in frame.\nIDEA: <var:prompt>\n>';
    await page.evaluate(sample => {
        const original = window.mpRequest;
        window.mpRequest = (route, payload) => {
            const value = payload.prompt;
            if (route !== 'InspectMagicPrompt' || !value.startsWith('<setvar')) return original(route, payload);
            const opener = value.indexOf('<mpprompt[');
            const body = value.indexOf(':', opener) + 1;
            const start = value.indexOf('>', body);
            const close = sample.length - 1;
            const fixed = value.endsWith('</mpprompt>');
            const pieces = [
                { name: 'setvar', start: 0, body: 24, end: 27, depth: 0 },
                { name: 'Text', start: 24, end: 26, depth: 1 },
                { name: 'Text', start: 27, end: opener, depth: 0 },
                { name: 'mpprompt', start: opener, body, end: fixed ? value.length : start + 1, depth: 0 },
                { name: 'Text', start: body, end: start, depth: 1 }
            ];
            return Promise.resolve({ pieces, issues: fixed ? [] : [{ opener, body, start, end: start + 1,
                message: 'mpprompt ends here', related: { start: close, end: close + 1 } }] });
        };
        document.getElementById('alt_prompt_textbox').value = sample;
    }, sample);
    for (const width of [1200, 390]) {
        await page.setViewportSize({ width, height: 850 });
        await launch.click();
        const preview = page.getByRole('button', { name: 'Preview fix' });
        await preview.waitFor();
        const mark = page.locator('.mp-close-mark');
        if (await mark.textContent() !== '>') throw new Error('Missing exact boundary');
        if (!await page.getByText(/rest of HARD CONSTRAINTS and IDEA fall outside/).isVisible()) throw new Error('Missing consequence');
        if (!await page.getByRole('button', { name: 'setvar duration = 15', exact: true }).isVisible()) throw new Error('Scalar not compact');
        if (await page.locator('.mp-boundary-row .mp-disclosure').getAttribute('aria-expanded') !== 'true') throw new Error('Affected tag collapsed');
        if (!await source.evaluate(el => el.scrollTop > 0)) throw new Error('Offscreen boundary on open');
        const focused = await source.evaluate(el => { el.focus(); return getComputedStyle(el).backgroundColor; });
        const unfocused = await source.evaluate(el => { el.blur(); return getComputedStyle(el).backgroundColor; });
        if (focused !== unfocused) throw new Error('Editor background changes on focus');
        await preview.click();
        const restored = await page.locator('.mp-restored-mark').textContent();
        if (restored !== sample.slice(sample.indexOf('>', sample.indexOf('<Subject')), -1)) throw new Error('Wrong restored span');
        if (await source.inputValue() !== sample) throw new Error('Preview mutated source');
        await page.getByRole('button', { name: 'Cancel', exact: true }).click();
        if (await mark.textContent() !== '>') throw new Error('Cancel lost the boundary');
        await preview.click();
        await page.getByRole('button', { name: 'Apply to scratch prompt' }).click();
        await page.getByText('No structural issues found').waitFor();
        if (await source.inputValue() !== sample + '</mpprompt>') throw new Error('Wrong repair');
        if (await page.locator('#alt_prompt_textbox').inputValue() !== sample) throw new Error('Generate prompt modified');
        await page.keyboard.press('Escape');
    }

}
