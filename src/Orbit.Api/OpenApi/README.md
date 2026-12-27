# Selecting an OpenAPI artifact

[artifacts.json](artifacts.json) is the checked publication catalog. Generation, freshness
and compatibility use the same declarations. Each entry contains exactly `id`,
`httpVersion`, `revision`, `documentName`, `path`, `deprecated` and `replacement`. The first
five are strings and form the stable identity. `deprecated` is a boolean. `replacement` is
another identity or null. Each path is a repository-relative file.

| Identity | HTTP header selection | Revision | Repository path |
| --- | --- | --- | --- |
| `orbit-http-v1-r1` | omitted or `api-version: 1.0` | deprecated legacy | `src/Orbit.Api/openapi.json` |
| `orbit-http-v2-r1` | `api-version: 2.0` | deprecated legacy | `src/Orbit.Api/openapi_v2.json` |
| `orbit-http-v1-r2` | omitted or `api-version: 1.0` | corrected enums | `src/Orbit.Api/openapi_v1-r2.json` |
| `orbit-http-v2-r2` | `api-version: 2.0` | corrected enums | `src/Orbit.Api/openapi_v2-r2.json` |

The legacy files keep known inaccuracies. FrequencyUnit, DayOfWeek and InstanceStatus
promise integer-only output. ScheduledReminderWhen advertises snake_case names instead of
the canonical response names of MVC. The r2 entries replace them. Deprecation is catalog
metadata, so the bytes of an existing artifact keep their meaning.

An immutable consumer selection is a full 40-character producer commit plus an exact
catalog identity. Read the catalog at that commit and verify the identity, the HTTP version
and the path. Then read the artifact at the same commit. Reject an unknown identity, a
mismatched version, a missing file and a malformed commit. There is no arbitrary URL
selector and no fallback to another artifact. A pin with only a SHA selects `openapi.json`.

A revision changes the documentation only. It does not change a request header, a route, a
default or a runtime DTO. The r2 schemas publish the canonical output names plus an
undefined Int32 numeric fallback. Separate request components accept case-insensitive
names, comma-separated names and bounded numeric strings. Only the reminder inputs also
accept the aliases `same_day` and `day_before`. JSON Schema integer cannot distinguish the
tokens `1`, `1.0` and `1e0`. The MVC enum converter rejects the last two.

Run these commands from the repository root:

```sh
dotnet build Orbit.slnx
python3 .github/scripts/openapi_artifacts.py freshness
python3 .github/scripts/openapi_artifacts.py plan --base origin/main
dotnet test tests/Orbit.Infrastructure.Tests --filter 'FullyQualifiedName~HabitEnumContractTests|FullyQualifiedName~ReminderInputContractTests|FullyQualifiedName~HabitScheduleContractTests|FullyQualifiedName~ApiVersioningTests'
python3 -m unittest discover -s .github/scripts -p 'test_openapi_artifacts.py'
```

Each build of `Orbit.Api` generates the documents with [GenerateDocuments.targets](GenerateDocuments.targets). It
runs the generator of `Microsoft.Extensions.ApiDescription.Server` without the fixed two-minute limit of
`dotnet-getdocument`, so a busy machine still builds. The limit is `OrbitOpenApiGenerationTimeoutSeconds`, 1800 by
default. `-p:OpenApiGenerateDocuments=false` skips the generation. `OpenApiBuildGenerationTests` holds the generator
for over two minutes and expects every document.

Freshness requires each catalog artifact to be committed, present and identical to the
normal generation, including the complete file list of the generator. The compatibility
planner reads the target commit and its catalog. A published identity or path cannot be
removed, renamed or substituted. An artifact that is absent from the target is a first
publication with no prior comparison.

On each pull request, `ci.yml` runs `.github/scripts/openapi-breaking.sh` with the oasdiff release that it pins by
checksum. It compares the v1 document and each additional stream with the target branch. One change that breaks an
installed app fails the check.

[`.github/openapi-removed-routes.txt`](../../../.github/openapi-removed-routes.txt) lists a retired route that no app reads,
one oasdiff error per line, in the form `<METHOD> <path> api path removed without deprecation`. The landing page alone
called the retired iPhone list route. Add a line only for a route that no released app calls.

The tooling rebuilds each canonical path from a validated ASCII catalog identity. It rejects
a file whose symlink leaves the repository. It never resolves a path that the generator cache
supplies. A target ref must resolve to a full 40-character hexadecimal commit before the
tooling reads a file at that commit.

## Deprecated names

An `[Obsolete]` action or property is published with `deprecated: true` and the extension
`x-sunset`. `DeprecationSunset.Date` holds the one sunset date, so the OpenAPI breaking-change
gate accepts the deprecation. A deprecated name keeps its behaviour until the release that raises
`AppConfig.MinSupportedVersion` past every app that reads it, and then it leaves.

| Deprecated name | Read or call instead |
| --- | --- |
| `PUT /api/Profile/proactive-astra` | `PUT /api/Profile/proactive-ai` |
| `ProfileResponse.hasTriedAstra` | `ProfileResponse.hasTriedAi` |
| `ProfileResponse.proactiveAstraEnabled` | `ProfileResponse.proactiveAiEnabled` |
| `UserDataExport` `proactiveAstraEnabled`, `storedProactiveAstraEnabled` | `proactiveAiEnabled`, `storedProactiveAiEnabled` |
| MCP tool `set_proactive_astra` | `set_proactive_ai` |
| each previous key of `GET /api/config`, such as `astra_parts_disabled` | the same key with the `ai_` prefix, such as `ai_parts_disabled` |
| the key `orbit_guided_flows` of `GET /api/config`, always on with no row (`RetiredFeatureFlagKeys`) | nothing: every screen is the guided one |

The deprecated profile fields stay required, so their removal takes the required-property path of
the gate. The components `AstraPlan`, `AstraPlanStep` and `AstraNextAction` keep their published
names: a response reaches them through a nullable `oneOf`, and the gate reports a new `oneOf`
member when a component name changes. `PublishedSchemaNames` pins them.

## Contract documents

- [AdaptivePlacement.md](AdaptivePlacement.md)
- [AiDateContext.md](AiDateContext.md)
- [AiPlans.md](AiPlans.md)
- [AnswerComposition.md](AnswerComposition.md)
- [AppleIntegrations.md](AppleIntegrations.md)
- [EvalPendingOperations.md](EvalPendingOperations.md)
- [ExistingParentPreviews.md](ExistingParentPreviews.md)
- [GamificationReadBlocks.md](GamificationReadBlocks.md)
- [HabitMonth.md](HabitMonth.md)
- [HabitRanking.md](HabitRanking.md)
- [Onboarding.md](Onboarding.md)
- [QuestionBlocks.md](QuestionBlocks.md)
- [SameTitleDetail.md](SameTitleDetail.md)
- [ServerConversations.md](ServerConversations.md)
