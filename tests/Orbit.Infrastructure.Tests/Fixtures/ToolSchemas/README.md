# AI tool schema baseline

`inlined.json.gz` is the reviewed baseline of the tool schemas. It holds the source schema of each registered `IAiTool` with no references, under the key `source/<tool name>`. MCP shows these schemas to outside clients, so a change of this file is a change for them.

The file holds schemas only. It holds no account data, no API credential and no provider response text.

The tools that the model of the chat sees are not here. They are in `src/Orbit.Application/Chat/Loop/tools.json`, and `LoopToolsTests` compares them with the source schemas.

## The equivalence test

`AiInputBudgetTests.Schemas_ExpandToTheReviewedInlinedContractWithinServerDepth` compacts each source schema, expands each reference again and compares the result with the baseline. The compactor (`ToolSchemaReferences`) keeps one recursive habit definition and shares identical schema blocks inside a tool.

The recursion expands to the server limit. The limit is five habit levels, including the root. For `create_sub_habit` the limit is four remaining levels. A compact schema admits deeper shapes. The server check rejects them. The command handlers also check the configured depth against the existing parents.

## Amend the baseline

- Change only the entries of the tools that the pull request names. A new tool needs a new entry. A removed tool loses its entry.
- Copy the changed properties, descriptions and required entries from the source schema of the tool. Keep every other type, constraint, enum and required entry.
- Never write the baseline from the compactor under test. The comparison would then compare the compactor with its own output.
- The gzip container bytes can differ. Compare the decompressed JSON, and check that only the changed tools differ.
