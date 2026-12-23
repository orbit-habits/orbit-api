# Coding standards

The analyzers and the tests name a rule of this file by its id. A lint rule, a type or a test already enforces most of them.

## Code

- CODE-1 **No workaround:** Find the root cause of each bug. Do not commit `TODO`, `FIXME`, `HACK`, an empty `catch`, or an unjustified `null!`. Check: `ORBIT0010` for an empty `catch`, `ORBIT0012` for a member set to `null!` or `default!`.
- CODE-2 **No dead code:** Delete a method, a type, a parameter or a branch when your change leaves it unused.
- CODE-3 **Logging:** Inject `ILogger<T>`. Write the message in English with PascalCase properties. Use Debug for routine success and AI call detail. Use Information only for a rare business event. Use Warning for a recoverable fault. Use Error for a fault that needs action. Do not add a `LogError` that repeats an exception that Sentry captures. Check: `ORBIT0011` for an Information-level log in AI code.
- CODE-4 Validate each edge case: date and time ranges, numeric bounds, required fields, and fields that exclude each other. A frontend check does not count.

## Defects that no gate catches

Review checks each of these defects.

- DEFECT-1 A DTO field that you rename, remove or retype while a shipped client still reads it. Also `MinSupportedVersion` that you raise before the carrying build is live.
- DEFECT-2 A user-facing date that the code computes from a UTC instant.
- DEFECT-3 A background job that assumes the server-local "today".
- DEFECT-4 A field, a flag, an exit code or a response shape from an external interface, with no evidence in the pull request body. Confirm it against a real response or the installed source. A Cloudflare GraphQL query in a `.md` file is checked by `infra/graphql-docs.test.mjs` against `infra/evidence/cloudflare-graphql-agent-queries.json`. A scheduled probe of a path that such a query counts is checked by `infra/probe-user-agent.test.mjs` (class `probe-user-agent-excluded`). A saved Terraform plan fixture is checked by `infra/plan-fixtures.test.mjs` against `infra/evidence/terraform-provider-schema.json`. A Markdown fence is read only by `tools/markdown-fences.mjs`, and `tools/__tests__/markdown-fences.test.mjs` fails on a second reader (class `graphql-fence-container-nesting`).
- DEFECT-5 A full-title match (`HabitNameMatcher.MentionsTitle`, `NamesTitleAfter`, `HabitSetRequestScope.Names*`) against assistant or card text. The server cuts a long title in a card label, so the match answers "no". Use `CardLabel.Mentions`. Check: `CardLabelTitleMatchGuardTests`.

## Tests

- TEST-1 A handler test uses the real Application and Domain code. It mocks only the Infrastructure ports with NSubstitute.
- TEST-2 **No stale round ask flag** (class `stale-round-ask-flag`): A guard of the `ai_change_plan` ask path is state keyed by the ask it refused (`AskRefusalLedger`, `AskedRecords`, `AskNeededRefused`), never a plain bool of `ToolExecutionAccumulator` that one round sets and a later round reads. Check: `AskRoundFlagGuardTests` reflects over the accumulator and fails on a settable bool that is not in its allowlist of whole-turn facts.

## Tests that lie

A green check does not prove that the code is right. These tests pass while the code is wrong, so they do not count as the test that fails without a fix.

- LIE-1 Tautological test. The expected value restates the code: a constant asserted equal to the value it holds, or an expected value computed the way the code computes it, by a call of a production method or by the same logic written in the test. Examples: `HabitLimits.MaxTitleLength.Should().Be(100)` and `response.Query.DateFrom.Should().Be(HabitRankingPeriodRange.Resolve(window, 6, today).From)`. Take the expected value from an independent source: the ticket, a worked example, a recorded response. Check: `ORBIT0006` for C#, `infra/js-test-echoes-constant.test.mjs` for JavaScript.
- LIE-2 Structure-sensitive test. The test reads a `.cs` source file as text and checks its layout, order or names. It breaks on a safe refactor and passes when the behaviour is wrong. Call the handler, the endpoint or the type instead. A repository-wide guard test (a ban that scans every file) lives in a `Guards` folder of its test project. Check: `ORBIT0005`.
- LIE-3 A test that cannot fail. A substitute replaces the code under test or hides its real failure modes. Substitute only a port that Infrastructure implements: a repository, the unit of work, a clock or date service, and an outside service (OpenAI, Stripe, Firebase, Amazon SES, VAPID). Never substitute a handler, `IMediator`, a domain type or an Application service in a test that a pull request adds or changes. When code is hard to test without that substitute, change its interface. Check for IMediator: `ORBIT0008`. Check for an analyzer condition: Stryker logical mutants, 0 survivors.
- LIE-4 A test that passes on the code before the fix does not prove the fix. Run it red before the fix.
- LIE-5 Real elapsed time bound. The test asserts an upper bound on a `Stopwatch` value or on the difference of two real clock reads. A loaded runner fires a real timer late, so the test fails at random. A `BeCloseTo` against a real clock read is the same bound, because its tolerance limits the gap between two reads. Drive the deadline with a fake `TimeProvider`, or assert the behaviour that bounds the time. Assert a fixed instant exactly, or bracket a timestamp with `BeOnOrAfter` and `BeOnOrBefore`. A test may print a measured time. It never asserts a bound on it. Check: `ORBIT0007`.
- LIE-6 Raw arguments after preparation. A test calls `PrepareIntentAsync` and then passes the same raw arguments to `ExecuteAsync`, so it skips the prepared arguments that production executes (`AgentOperationExecutor` runs `PreparedToolIntent.ExecutionArguments`). Execute `prepared.ExecutionArguments` instead. Check: `ORBIT0009`.
