# Testing

Run these commands from the extension root in a SwarmUI checkout.

## C# checks

The C# projects require a built SwarmUI host. The solution builds both the extension and the regression executable. Run the executable to exercise the C# checks.

```sh
dotnet build SwarmUI-MagicPromptExtension.sln
dotnet run --project Tests/PromptTags.csproj
```

The regression executable looks for host binaries in SwarmUI's `src/bin/live_release`. To use a different host build, pass `-p:SwarmBinaryDirectory=/absolute/path/to/swarm/bin` to `dotnet run`. The checks compile the extension sources and use SwarmUI's actual prompt parser without calling an LLM or image backend.

Use the current SwarmUI engine source to check per-image Skip If handling before rebuilding the host.

```sh
MP_TEST_DECISION_BATCH=1 dotnet run --project Tests/PromptTags.csproj -p:UseSwarmEngineSource=true
```

This source-linked check intentionally replaces the engine type from the existing binary (compiler warning CS0436). The batch check verifies a silent skip on engines with `PreGenerationEventParams.SkipGeneration()` and a readable generation error on older engines. `MP_TEST_DECISION_CATALOG=1` optionally verifies the public OpenRouter model-list endpoint; it does not call inference or require an API key.

## Frontend checks

```sh
node --test frontend-tests/*.test.cjs
```

For browser checks, start the fixture server. It uses Bootstrap, dropdown handlers, and theme assets from the parent SwarmUI checkout.

```sh
python3 frontend-tests/ui-fixture.py
```

In a second terminal at the extension root, run the browser checks.

```sh
playwright-cli -s=magicprompt-tests open http://127.0.0.1:8767 --browser=chromium
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/inspector-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/dropdowns-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/model-order-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/model-style-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/settings-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/provider-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/decision-models-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/decision-library-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/decision-generate-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/decision-picker-review-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/decision-question-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/stats-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/stats-preferences-ui.browser.js
playwright-cli -s=magicprompt-tests run-code --filename=frontend-tests/stats-copy-ui.browser.js
```

The fixture mocks all API calls and uses a separate browser origin. It does not load or change real user settings. Checks cover instruction creation/editing, cancel, failed saves and retries, model searches and preference exclusivity, Escape handling, repeated modal cycles, prompt history actions and keyboard activation, and mobile overflow. The C# checks also cover provider migration and supported request schemas.

The fixture includes SwarmUI’s real dropdown event handlers to verify the default model uses the native menu without duplicate dropdowns. Preference picker checks cover search, checkboxes, chips, Clear, matching theme colors, keyboard control, and mobile placement. Model-order tests check newest-first OpenRouter dates, pinned favorites, stable ties, and unchanged local catalog order.

Model-order browser checks exercise both preference lists and their selected chips with deliberately conflicting names and dates, stable ties, missing catalog IDs, search filtering, and local provider order.

Model-style checks load SwarmUI’s generation-page stylesheet and compare actual menu, search, and row styles across the sidebar, default model, favorites, and blocked models. They also verify favorite stars and native selection.

OpenRouter decision checks use offline fixtures for the native typed payload/response, malformed answers and evaluator refusals, input/request pricing, model catalog filtering, legacy settings migration, and independent model preferences. They never call paid inference. Browser checks cover independent decision preferences, the native searchable model menu, cancel/save/reopen, provider switching, and mobile placement.

Decision parity checks cover the Generate model override and independent preset refresh, shared model-menu stars/blocks, parameter rebuilding, and the Decisions library layout/search/editor/save/cancel/import/export behavior.

Decision cache checks repeat seeds 42–51 through the prompt handler and verify six accepted responses and four per-image skips, unchanged stats, settings invalidation, concurrent request sharing, metadata isolation, evaluator recovery, cancellation, and eviction. These use offline provider/evaluator fixtures and an isolated settings store; no paid inference is used.

Picker review checks cover keyboard model selection and default recovery, visible and accessible blocked-selection warnings, stale preset isolation, and case-insensitive decision preferences. The C# catalog check verifies preference saves retain the public catalog while applying the updated favorites and blocks.

Stats browser checks cover catalog ordering and independent loading, both Skip If windows and sort directions, unavailable versus zero metrics, prompt preference persistence and failures, reset permission and stale refreshes, keyboard focus, and narrow-screen layout.

The selected-model marker follows the live Generate dropdown (including SwarmUI's non-bubbling change events), keeps exact provider/model identity, survives blocking the selected model, and remains discoverable in collapsed groups without changing sort order.

Cost checks also cover raw usage precision, missing/invalid/free charges, historical compatibility, known-cost response and Skip If cohorts, billed parser failures, concurrent usage, cache reuse, and reset races. Frontend checks verify prompts per dollar, unknown/free/zero displays, cost and response-time sorts, latency placement, and responsive Stats layout. All provider responses are offline fixtures; no paid inference is used.

Stats copy checks exercise the real clipboard, keyboard activation, the HTTP fallback inside the modal focus trap, clipboard denial, and very large finite estimates at mobile and desktop widths. Accounting regressions cover invalid optional UTF-16 metadata and decimal aggregate overflow without losing successful requests or raw usage.
