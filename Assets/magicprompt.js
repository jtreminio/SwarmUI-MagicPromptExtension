/**
 * magicprompt.js
 * Core functionality and utilities for the MagicPrompt extension.
 * 
 * This file has been updated to move settings-related functions to settings.js
 */

'use strict';

// Swarm routes generation failures through its shared toast handler. Keep the
// server's skip/queue behavior, but report MagicPrompt failures only in the console.
if (typeof showError === 'function') {
    const originalShowError = showError;
    showError = function (message, ...args) {
        if (typeof message === 'string' && message.startsWith('MagicPrompt:')) {
            console.error(message);
            return;
        }
        return originalShowError.call(this, message, ...args);
    };
}

// Shared state for prompt tools. Provider settings are loaded from the server.
window.MP = {
    initialized: false,
    allInstructionNames: [],
    settings: { backend: 'openrouter', model: '', backends: {}, instructions: { custom: {} }, blockedModels: {}, favoritedModels: {} },
    APIClient: {
        makeRequest(payload) {
            return new Promise((resolve, reject) => {
                genericRequest('MagicPromptPhoneHome', payload, data => {
                    if (data.success) resolve(data);
                    else reject(new Error(data.error || 'API request failed'));
                }, 0, error => {
                    console.error('MagicPrompt API request failed:', error);
                    reject(new Error(error));
                });
            });
        }
    },
        ResponseHandler: {
            handleResponse(response, action) {
                if (!response) {
                    console.error('No response received');
                    return this.showError('No response received from LLM');
                }
                if (response.error) {
                    console.error('Response error:', response.error);
                    return this.showError(response.error);
                }
                if (!response.response) {
                    console.error('Response missing content');
                    return this.showError('Empty response received from LLM');
                }
            },

            handleMagicResponse(response) {
                const promptBox = document.getElementById('alt_prompt_textbox');
                if (promptBox) {
                    promptBox.value = response;
                    triggerChangeFor(promptBox);
                    promptBox.focus();
                    promptBox.setSelectionRange(0, promptBox.value.length);
                }
            },
            showError(error) {
                let errorMessage = error;
                if (typeof error === 'string' && error.includes('Provider returned error')) {
                    const match = error.match(/Provider returned error.*?:(.*)/);
                    if (match?.[1]) {
                        errorMessage = match[1].trim();
                    }
                }
                console.error('MagicPrompt:', errorMessage);
                return null;
            }
        }
};

/**
 * Adds a "MagicPrompt Settings" link into the Magic Prompt group in the
 * Generate tab's left sidebar (alongside the extension's other parameter
 * fields). Clicking it opens the prompt tools settings.
 * @returns {void}
 */
function addSidebarSettingsLink() {
    const groupId = 'magicpromptautoenable';
    const linkId = 'magicprompt_sidebar_settings_link';
    // The group's content is regenerated whenever the parameter list rebuilds,
    // so (re)append the link as part of postParamBuildSteps and also run it now
    // in case the parameters were already built before this ran.
    const build = () => {
        const group = document.getElementById(`input_group_content_${groupId}`);
        if (!group || document.getElementById(linkId)) {
            return;
        }
        group.append(createDiv(linkId, 'keep_group_visible',
            `<button type="button" class="basic-button" onclick="showSettingsModal()">MagicPrompt Settings</button>`));
        group.append(createDiv('magicprompt_inspector_link', 'keep_group_visible',
            `<button type="button" class="basic-button" onclick="mpShowInspector(this)">Inspect prompt</button>`));
        group.append(createDiv('magicprompt_stats_link', 'keep_group_visible',
            `<button type="button" class="basic-button" onclick="mpShowStats(this)">Stats</button>`));
    };
    if (typeof postParamBuildSteps !== 'undefined') {
        postParamBuildSteps.push(build);
    }
    build();
}

function wildcardSeedGenerator() {
    document.addEventListener('click', function (e) {
        const MAX_WC_SEED = 4294967295;
        const extensionEnabled = document.getElementById('input_group_content_magicpromptautoenable_toggle');
        const generateEnabled = document.getElementById('input_mpgeneratewildcardseed');

        if (
            !e.target
            || e.target.id !== 'alt_generate_button'
            || !extensionEnabled
            || !extensionEnabled.checked
            || !generateEnabled
            || !generateEnabled.checked
        ) {
            return;
        }

        let wildcardSeedElem = getRequiredElementById('input_wildcardseed');
        wildcardSeedElem.value = Math.floor(Math.random() * MAX_WC_SEED);
        triggerChangeFor(wildcardSeedElem);
    }, true);
}

function magicPromptRefineImage(src) {
    let metadataFull;
    try {
        let readable = interpretMetadata(currentMetadataVal);
        metadataFull = readable ? JSON.parse(readable) : {};
        if (typeof metadataFull.sui_image_params?.prompt !== 'string') {
            showError('Refine Img requires a finalized prompt in the selected image metadata.');
            return;
        }
    } catch (error) {
        showError(`Refine Img could not read the selected image metadata: ${error.message}`);
        return;
    }
    toDataURL(src, url => {
        let inputOverrides = {
            initimage: url,
            initimagecreativity: 0,
            images: 1,
            prompt: metadataFull.sui_image_params.prompt
        };
        let metadata = metadataFull.sui_image_params;
        if ('seed' in metadata && !('refinercontrolpercentage' in metadata)) {
            inputOverrides.seed = metadata.seed;
        }
        let togglerInit = getRequiredElementById('input_group_content_initimage_toggle');
        let togglerRefine = getRequiredElementById('input_group_content_refineupscale_toggle');
        let togglerInitOriginal = togglerInit.checked;
        let togglerRefineOriginal = togglerRefine.checked;
        togglerInit.checked = false;
        togglerRefine.checked = true;
        triggerChangeFor(togglerInit);
        triggerChangeFor(togglerRefine);
        mainGenHandler.doGenerate(inputOverrides, {}, actualInput => {
            actualInput.extra_metadata ||= {};
            actualInput.extra_metadata.mp_is_refining = true;
            actualInput.extra_metadata.mp_refined_prompt = metadata.prompt;
            if (typeof metadataFull.sui_extra_data?.original_prompt === 'string') {
                actualInput.extra_metadata.original_prompt = metadataFull.sui_extra_data.original_prompt;
            }
            let variables = metadataFull.sui_extra_data?.mp_variables;
            if (variables && typeof variables === 'object' && !Array.isArray(variables)) {
                actualInput.extra_metadata.mp_refined_variables = JSON.stringify(variables);
            }
            togglerInit.checked = togglerInitOriginal;
            togglerRefine.checked = togglerRefineOriginal;
            triggerChangeFor(togglerInit);
            triggerChangeFor(togglerRefine);
        });
    });
}

registerMediaButton('Refine Img', magicPromptRefineImage, 'Refines this image using its finalized prompt', ['image'], true, true);

function mpGenerateWithSavedResponses() {
    let metadata;
    try {
        metadata = JSON.parse(interpretMetadata(currentMetadataVal));
    } catch { /* Images without readable Swarm metadata cannot be resumed. */ }
    const extra = metadata?.sui_extra_data;
    if (typeof extra?.original_prompt !== 'string' || typeof extra.mp_response_layout !== 'string'
        || !extra.mp_responses || typeof extra.mp_responses !== 'object' || Array.isArray(extra.mp_responses)) {
        showError('This image has no saved MagicPrompt responses to reuse.');
        return;
    }
    const overrides = { prompt: extra.original_prompt, images: 1 };
    for (const key of ['seed', 'wildcardseed', 'wildcardseedbehavior']) {
        overrides[key] = metadata.sui_image_params?.[key] ?? null;
    }
    mainGenHandler.doGenerate(overrides, {}, input => {
        input.extra_metadata ||= {};
        input.extra_metadata.mp_reuse_responses = JSON.stringify({ layout: extra.mp_response_layout, responses: extra.mp_responses });
    });
}

registerMediaButton('Generate with saved MP responses', mpGenerateWithSavedResponses,
    'Use this image’s original prompt and saved responses. Only Groups selects which remaining tags to run.', ['image'], false, false);

/** Display the captured MP Prompt before Negative Prompt, keeping other variables in place. */
if (typeof getFormattedMetadataEntries === 'function') {
    const originalGetFormattedMetadataEntries = getFormattedMetadataEntries;
    getFormattedMetadataEntries = function (metadata) {
        const formatted = originalGetFormattedMetadataEntries(metadata);
        const entries = formatted.entries;
        const layoutIndex = entries.findIndex(entry => entry.id === 'mp_response_layout');
        if (layoutIndex >= 0) entries.splice(layoutIndex, 1);
        const responses = entries.find(entry => entry.id === 'mp_responses');
        if (responses) responses.key = 'MP Responses';
        const decisionsIndex = entries.findIndex(entry => entry.id === 'mp_decisions');
        if (decisionsIndex >= 0) {
            try {
                const records = JSON.parse(entries[decisionsIndex].compareValue);
                const summaries = records.map(record => {
                    const title = record.decision?.title || record.decision?.question || `Tag ${record.tag_index + 1}`;
                    const model = record.source?.model ? ` · ${record.source.model}` : '';
                    return `${title} — ${mpDecisionAnswer(record)}${model}`;
                });
                const replacement = originalGetFormattedMetadataEntries(JSON.stringify({
                    sui_image_params: {}, sui_extra_data: { 'MP Decisions': summaries.join('\n') }
                })).entries;
                if (replacement.length) entries.splice(decisionsIndex, 1, ...replacement);
            }
            catch { /* Keep Swarm's generic metadata display for invalid records. */ }
        }
        const variablesIndex = entries.findIndex(entry => entry.id === 'mp_variables');
        if (variablesIndex < 0) {
            return formatted;
        }
        let variables;
        try {
            variables = JSON.parse(entries[variablesIndex].compareValue);
        }
        catch {
            return formatted;
        }
        // Swarm displays the stored lowercase `prompt` key as "Prompt".
        const promptKey = variables && Object.keys(variables).find(key => key.toLowerCase() === 'prompt');
        if (!promptKey || typeof variables[promptKey] !== 'string' || !variables[promptKey]) {
            return formatted;
        }
        const prompt = variables[promptKey];
        delete variables[promptKey];
        // Reuse Swarm's formatting for escaping, copy buttons, and nested variables.
        const replacement = originalGetFormattedMetadataEntries(JSON.stringify({
            sui_image_params: {},
            sui_extra_data: {
                'MP Prompt': prompt,
                ...(Object.keys(variables).length > 0 ? { mp_variables: variables } : {})
            }
        })).entries;
        const promptEntry = replacement.shift();
        promptEntry.id = 'mp_variable_prompt';
        promptEntry.breakAfter = true;
        entries.splice(variablesIndex, 1, ...replacement);
        let insertIndex = entries.findIndex(entry => entry.id === 'negativeprompt');
        if (insertIndex < 0) {
            insertIndex = entries.findLastIndex(entry => ['prompt', 'Original Prompt', 'Interpreted Prompt'].includes(entry.id)) + 1;
        }
        entries.splice(insertIndex, 0, promptEntry);
        return formatted;
    };
}

function mpDecisionAnswer(record) {
    if (record.status !== 'ok') return record.message || `Error: ${record.error || 'Decision unavailable'}`;
    const skipped = record.generation_skipped === true ? ' · Generation skipped' : '';
    if (typeof record.answer === 'boolean') {
        const yes = Array.isArray(record.probabilities) ? record.probabilities[1] : record.probabilities?.true;
        return `${record.answer ? 'Yes' : 'No'}${Number.isFinite(yes) ? ` (${Math.round(yes * 100)}% probability of Yes)` : ''}${skipped}`;
    }
    if (record.decision?.type === 'score' && typeof record.answer === 'number') {
        return `${record.answer.toFixed(2)} / ${(record.decision.options?.length || 1) - 1}`;
    }
    return String(record.answer ?? 'Unavailable') + skipped;
}

/**
 * Initializes on DOM load
 */
document.addEventListener("DOMContentLoaded", async function () {
    try {
        if (MP.initialized) return;
        MP.initialized = true;
        initSettingsModal();
        addSidebarSettingsLink();
        // Initialize settings
        await loadSettings();
        mpInstallDecisionControlHandling();
        if (typeof postParamBuildSteps !== 'undefined') postParamBuildSteps.push(() => updateModelListOnLeft(true));
        updateModelListOnLeft(true);
        // Populate instruction prefixes for autocomplete
        mpRefreshInstructionPrefixes();
        // Setup auto wildcard seed generation on Generate click (capture phase, before onclick)
        wildcardSeedGenerator();
        await Promise.all([fetchModels(), fetchModels(mpDecisionModelSettings()).catch(() => {})]);
        updateModelListOnLeft(true);
    } catch (error) {
        console.error('Error initializing MagicPrompt:', error);
        MP.ResponseHandler.showError('Failed to initialize MagicPrompt: ' + error.message);
    }
});

function mpRefreshInstructionPrefixes() {
    for (const name of MP.allInstructionNames) delete promptTabComplete.prefixes[`mpprompt[${name}]`];
    const instructions = ['prompt'];
    if (MP.settings?.instructions?.custom) {
        for (const [, instruction] of Object.entries(MP.settings.instructions.custom)) {
            if (instruction && !instruction.deleted && instruction.title) {
                instructions.push(instruction.title);
            }
        }
    }
    MP.allInstructionNames = instructions;

    for (const name of instructions) {
        const prefixName = `mpprompt[${name}]`;
        promptTabComplete.prefixes[prefixName] = {
            name: prefixName,
            description: `Send prompt to LLM using "${name}" instruction`,
            completer: () => [
                `\nUsing instruction: ${name}`,
                '\nEnter your prompt text after the colon.',
                `\nExample: "<mpprompt[${name}]:your prompt here>"`
            ],
            selfStanding: false,
            isAlt: false
        };
    }
}

window.mpRefreshInstructionPrefixes = mpRefreshInstructionPrefixes;

/** Complete the active mpprompt header before Swarm handles ordinary tag completion. */
function mpCompleteTagHeader(prompt, afterCursor) {
    const openings = /<mpprompt(?=\[|\|)/gi;
    while (openings.exec(prompt)) {
        const tail = prompt.slice(openings.lastIndex + 1);
        const rows = prompt[openings.lastIndex] === '|'
            ? mpCompletePipeOptions(prompt, tail, afterCursor, openings)
            : mpCompleteBracketOptions(prompt, tail, afterCursor, openings);
        if (rows !== null) return rows;
    }
    return null;
}

function mpCompleteBracketOptions(prompt, header, afterCursor, openings) {
    const parts = [];
    let quoted = false;
    let tagDepth = 0;
    let segmentStart = 0;
    for (let i = 0; i < header.length; i++) {
        const char = header[i];
        if (char === '\\' && /[<>"\\]/.test(header[i + 1] || '')) {
            i++;
        } else if (!quoted && char === '<' && /^<[A-Za-z][A-Za-z0-9_-]*(?:\[|:|>|$)/.test(header.slice(i))) {
            tagDepth++;
        } else if (tagDepth > 0) {
            if (char === '>' && !/^>[:;=8xX][-^']?[()\[\]DPp/\\|oO]/.test(header.slice(i))) tagDepth--;
        } else if (char === '"') {
            quoted = !quoted;
        } else if (!quoted && char === ']' && header[i + 1] === '|') {
            return mpCompletePipeOptions(prompt, header.slice(i + 2), afterCursor, openings);
        } else if (!quoted && /[\]<>]/.test(char)) {
            // Resume the search past this header, skipping any tag-like text inside its quotes.
            openings.lastIndex = prompt.length - header.length + i;
            return null;
        } else if (!quoted && (char === ';' || parts.length > 0 && char === ','
            && /^\s*(?:[A-Za-z_][A-Za-z0-9_.-]*\s*=|[A-Za-z0-9_.-]*$)/.test(header.slice(i + 1)))) {
            parts.push(header.slice(segmentStart, i));
            segmentStart = i + 1;
        }
    }
    // Let Swarm complete wildcard/variable names while the cursor is inside an assignment's tag.
    if (tagDepth > 0) return null;
    if (!parts.length) return null;
    const partial = header.slice(segmentStart);
    if (quoted || !/^\s*[A-Za-z0-9_.-]*$/.test(partial)) return [];
    const key = parts[0].trim() || document.getElementById('input_mpinstructions')?.value || 'prompt';
    const instructions = MP.settings?.instructions || {};
    const custom = instructions.custom || {};
    const instruction = custom[key] || Object.values(custom).find(item =>
        item && !item.deleted && item.title?.toLowerCase() === key.toLowerCase());
    const content = (instruction && !instruction.deleted ? instruction.content : instructions[key]) || instructions.prompt || '';
    const names = [...new Set(Array.from(content.matchAll(/<var:([A-Za-z_][A-Za-z0-9_.-]*)>/gi), match => match[1]))];
    const assigned = new Set(parts.slice(1).map(part => part.split('=')[0].trim()));
    const query = partial.trim().toLowerCase();
    const suffix = /^[\w.-]*/.exec(afterCursor)[0];
    const equals = /^\s*=/.test(afterCursor.slice(suffix.length)) ? '' : '=';
    return names.filter(name => !assigned.has(name) && name.toLowerCase().startsWith(query))
        .map(name => mpCompletionRow(prompt, partial.trimStart(), name + equals, suffix, name + '=',
            `Local to this tag; replaces <var:${name}> in instructions and prompt`)).filter(Boolean);
}

// Swarm replaces from the last '<' to the caret. The rest of the token stays in the editor.
function mpCompletionRow(prompt, partial, value, suffix, clean, desc) {
    const from = prompt.lastIndexOf('<');
    const to = prompt.length - partial.length;
    if (from > to || !value.endsWith(suffix)) return null;
    return { raw: true, name: prompt.slice(from, to) + value.slice(0, value.length - suffix.length), clean, desc };
}

function mpCompletePipeOptions(prompt, pipe, afterCursor, openings) {
    const header = pipe + afterCursor;
    const caret = pipe.length;
    const assigned = new Set();
    let start = 0;
    let quoted = false;
    let escapeQuotes = false;
    let escaped = false;
    let fragment, quotedAtCaret;
    for (let i = 0; i <= header.length; i++) {
        if (i === caret) {
            fragment = header.slice(start, i).trimStart();
            quotedAtCaret = quoted;
        }
        const char = header[i];
        if (i === header.length || !quoted && /[;:<>|]/.test(char)) {
            if (i < caret && char !== ';') {
                openings.lastIndex = prompt.length - caret + i;
                return null;
            }
            if (i < caret || start > caret) {
                const key = /^\s*([\w-]+)\s*=/.exec(header.slice(start, i));
                if (key) assigned.add(key[1].toLowerCase());
            }
            if (char !== ';') break;
            start = i + 1;
        } else if (escaped) {
            escaped = false;
        } else if (quoted && escapeQuotes && char === '\\') {
            escaped = true;
        } else if (char === '"') {
            if (!quoted) escapeQuotes = /^\s*(?:model|group)\s*=/i.test(header.slice(start, i));
            quoted = !quoted;
        }
    }
    const assignment = /^(model|print|group|decision)\s*=\s*(.*)$/is.exec(fragment);
    if (!assignment) {
        if (quotedAtCaret) return [];
        const keys = [['model', 'Choose the model for this tag'], ['print', 'Insert the response into the prompt'], ['group', 'Name a group for Only Groups'],
            ['decision', 'Override MP Decision Checks for this tag']];
        const suffix = /^[\w.-]*/.exec(afterCursor)[0];
        const equals = /^\s*=/.test(afterCursor.slice(suffix.length)) ? '' : '=';
        return keys.filter(([key]) => !assigned.has(key) && key.startsWith(fragment.toLowerCase()))
            .map(([key, desc]) => mpCompletionRow(prompt, fragment, key + equals, suffix, key + '=', desc)).filter(Boolean);
    }
    const key = assignment[1].toLowerCase();
    if (key === 'group') return [];
    const partial = assignment[2];
    const query = partial.replace(/^"/, '').toLowerCase();
    // Swarm keeps the text after the caret. Offer only values that can reuse that suffix.
    const suffix = quotedAtCaret ? /^(?:\\.|[^"\\])*"?/.exec(afterCursor)[0] : /^[^;:<>|"]*/.exec(afterCursor)[0].trimEnd();
    if (key === 'print' || key === 'decision') {
        const choices = key === 'print'
            ? [['true', 'Insert the response'], ['false', 'Keep the response for <mpresponse:N>']]
            : [['true', 'Run decision checks'], ['false', 'Skip decision checks']];
        return choices.filter(([value]) => value.startsWith(query))
            .map(([value, desc]) => mpCompletionRow(prompt, partial, value, suffix, value, desc)).filter(Boolean);
    }
    const models = Array.from(document.getElementById('input_mpmodelid')?.options || [])
        .filter(option => option.value && option.value !== 'loading' && !option.disabled)
        .map(option => [option.value, option.text]);
    models.push(['random', 'Random non-blocked model']);
    return models.filter(([id, title]) => id.toLowerCase().includes(query) || title.toLowerCase().includes(query))
        .map(([id, title]) => {
            const value = /[:;|<>"\\]/.test(id) || partial.startsWith('"') ? JSON.stringify(id) : id;
            return mpCompletionRow(prompt, partial, value, suffix, title, id);
        }).filter(Boolean);
}

(function () {
    const originalGetPossibleList = promptTabComplete.getPossibleList;
    promptTabComplete.getPossibleList = function (box) {
        const before = this.getPromptBeforeCursor(box);
        const after = getTextContent(box).substring(getTextSelRange(box)[0]);
        return mpCompleteTagHeader(before, after) ?? originalGetPossibleList.call(this, box);
    };
})();

promptTabComplete.registerPrefix('mpprompt', 'Prompt to be sent to LLM', (prefix) => {
    return [];
}, false);

promptTabComplete.registerPrefix('mporiginal', 'Placeholder for the original prompt', (prefix) => {
    return [];
}, true);

promptTabComplete.registerPrefix('mpresponse', 'Reference the LLM response from a previous mpprompt tag (0-indexed)', (prefix) => {
    return [
        '\nUse <mpresponse:N> to reference the LLM response from the Nth mpprompt tag (0-indexed).',
        '\nExample: <mpresponse:0> returns the response from the first mpprompt tag.',
        '\nApply filters only when inserting it: <mpresponse|"cat=dog","red":0>.',
        '\nUse "match=replacement" to replace, or "match" to delete.',
        '\nThis allows chaining: use one LLM response as input to another mpprompt.',
        '\nNote: You can only reference responses from mpprompt tags that appear BEFORE this reference.',
        '\nExample usage:',
        '\n  <mpprompt[Style A]:a sunset>',
        '\n  <mpprompt[Enhance]:Enhance this scene: <mpresponse:0>>'
    ];
}, false);
