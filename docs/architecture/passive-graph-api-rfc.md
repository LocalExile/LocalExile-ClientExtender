# RFC: PassiveGraphAPI — composable Atlas and passive trees

**Status:** Draft for discussion. `PassiveGraphAPI` is the proposed name of a ClientExtender update and its built-in API, not a separately installed mod. No runtime support or public API is shipped by this RFC.

**First target:** LocalExile with the LECE-supported PoE `3.29.3d` client. Mirage mechanics inspired by 3.28 and Atlas content inspired by 3.30 are consumers, not a promise of cross-build binary compatibility.

## Goal

Let multiple independent mods add, update, and remove nodes, connections, and clusters in the Atlas and character passive trees, including Ascendancy branches. The longer-term goal includes registering whole selectable custom Ascendancies, not only editing nodes in stock ones. A mod describes *what* it changes, using named keys; it does not publish its own replacement `.psg` or write shared tables directly. Two compatible mods should work together without knowing about each other. Incompatible edits should produce an actionable diagnostic, not a last-loaded winner, an unreadable tree, or a damaged save.

The same platform should let a mod attach new server-side gameplay to a node: an Atlas passive can influence map generation, and a character passive or Ascendancy can contribute a stat or a supported gameplay effect. The server owns allocation and effects; the client renders and inspects the result.

## Where this fits

Ship the graph SDK, compiler, and client artifact integration as part of LECE, with a shared graph model and separate `Atlas` and `Character` adapters. Mods use the built-in API and declare a compatible LECE SDK version; users install no additional dependency mod. Deployments without passive graph packs keep stock behavior. LocalExile/Gateway remains authoritative for allocations, saved-state migrations, and gameplay effects.

Ascendancy is a character subtree scope with additional validation for class, entry points, and its own point rules; its points are not interchangeable with ordinary passive or Atlas points. Registering a new selectable Ascendancy also requires agreement between the class catalog, native selection UI, protocol, and saved class/family identity.

| Existing LECE surface | Proposed use or gap |
| --- | --- |
| [LECE mod manifest and SDK](../api/sdk-core.md) | Express the required feature release through `nativeClient.sdkVersionRange` in a dual-side mod manifest and expose read-only key lookup through the built-in SDK after activation. Use mod dependencies only for actual cross-pack references. The runtime client load order must not be the graph merge policy. |
| [`.datpatch.json`, `DatPatchMerger`, `.merged-cache`, and row-map handshake](../guides/content-and-assets.md) | Reuse compatible table and mounting machinery, not its identity allocator or deployment semantics. `PassiveSkills` is not on the verified append list; `Stats` is closed. Start with existing supported stats. The current row-map check reports mismatches but does not reject admission or verify the bytes of a `.psg`. |
| [`IPassiveTreeService`](../api/sdk-world-filter-stats-camera.md#ipassivetreeservice) | Inspect allocated IDs and search the client tree for verification and tooling. It is not a graph writer or a trusted source for server allocations. |

LocalExile already has a [passive graph codec and analysis exporter](https://github.com/LocalExile/LocalExile/blob/d8334e79d16c9d0c718442a7c5b05b6d2bd85b6c/Agents/docs/dev/passive-graph-data.md) and [`AtlasPassives` connectivity rules](https://github.com/LocalExile/LocalExile/blob/d8334e79d16c9d0c718442a7c5b05b6d2bd85b6c/Modules/Core/Game/Passive/AtlasPassives.cs#L21-L55). Reuse the codec and validation where possible instead of starting a second `.psg` implementation. Its exporter does not install graphs. Preserve that boundary: deploy only opt-in overlays, without modifying the stock archive.

## Mod contract and conflict rules

Use versioned JSON first, with a C# builder later that emits the same declarations. Collect a complete mod dependency set and compile it before graph consumers start. Do not require a client `PostInit` callback to land before resources are cached. Code registrations for effects are separate from graph declarations and bind to the same validated keys.

Every custom item has a mod-owned key such as `mirage:sigil_ruzhan`, resolved within an extensible tree scope rather than an `atlasTree` boolean. A cluster here means a group of graph nodes, not the game's dynamic Cluster Jewel expansion. Stock references are symbolic and resolved by a build-specific catalog; stock edits and removals must declare the expected baseline. Node identity, table-row identity, and visual placement are separate. Missing required mods, target keys, or expected base values are errors. Optional integrations apply only if their declared dependency condition is satisfied; they do not conceal typos or incompatible targets.

| Operation | How it composes |
| --- | --- |
| `AddNode` / `AddCluster` / `AddEdge` | Reserve unique namespaced keys. Nodes and edges from different mods may refer to one another through declared dependencies. Duplicate creators of the same key are errors. |
| `UpdateNode` / `UpdateCluster` | Claim specific fields, not entire records. Edits to different fields compose. Identical, compatible assignments to the same field coalesce; different assignments fail unless an explicit compatibility patch names both mods, the affected claim, expected inputs, and the chosen result. Do not merge arrays or effect lists by accident: express keyed additions and removals. |
| `RemoveNode` / `RemoveCluster` / `RemoveEdge` | Remove only the named targets. Deleting a node conflicts with edits or references that still need it, including incident edges. Require explicit edge removals or rewiring; reject a broken graph. Remove stock content from play only through a verified disable operation that preserves its identity, not by deleting stock table rows. Removing foreign content requires an explicit compatible target, and removals that can affect allocations require a supported migration policy. |
| `AttachEffect` / `DetachEffect` | Use named effect bindings with explicit ownership. Independent effects coexist only where the server hook defines combination semantics. Replacing or removing another mod's binding requires an explicit compatibility declaration. |

Normalize keys and operations; validate dependency cycles, ownership, and preconditions; then resolve claims as a set. Do not use folder enumeration, registration time, or priority alone to resolve conflicting edits. For the same normalized inputs, base artifact, and prior ledger, output and diagnostics must be reproducible. Diagnostics name the tree, key, field or relation, involved mods, and the missing decision. Validate final references, stock invariants, branch entry points, and reachability; fail the candidate as a unit rather than silently dropping patches.

Illustrative graph input for two independently installed packs (shown together; syntax is not final). Each pack declares the compatible LECE SDK range in its own `mod.json`; that version gate is separate from the graph document's `schemaVersion`.

```json
{
  "schemaVersion": 1,
  "packs": [
    {
      "mod": "mirage",
      "patches": [
        {
          "tree": "Atlas",
          "op": "AddCluster",
          "key": "mirage:desert_sigils",
          "preferredAnchor": "stock:atlas/east",
          "allowNearby": true,
          "nodes": [{ "key": "mirage:sigil_ruzhan" }]
        },
        {
          "tree": "Atlas",
          "op": "AttachEffect",
          "target": "mirage:sigil_ruzhan",
          "effect": "mirage:map_sigil"
        }
      ]
    },
    {
      "mod": "cartography",
      "patches": [
        {
          "tree": "Atlas",
          "op": "AddCluster",
          "key": "cartography:expedition_routes",
          "preferredAnchor": "stock:atlas/east",
          "allowNearby": true,
          "nodes": [{ "key": "cartography:route_mastery" }]
        }
      ]
    }
  ]
}
```

## Layout

Each build adapter describes eligible attachment points, slot boundaries, occupancy, and cluster footprints. Keep valid existing placements by default: adding a mod should not silently move an existing cluster. For new clusters, use a stable key order, a defined distance metric within the allowed sector, and a stable slot-ID tie-break. A cluster can move from its preferred slot only when the declaration permits it. If no valid placement remains, report the competing claims and reject the candidate. Placement must not silently change the gameplay attachment edge or cross a class/Ascendancy boundary; moving to a different gameplay anchor requires an explicit alternate.

## Persistent identity, removal, and recovery

- **Server-owned ledger.** Keep stable `(tree scope, node key) → ID` mappings with the saves they interpret. Use one shared allocation pool until every consumer is shown to disambiguate IDs across trees. The packed `.psg` uses `u32` node IDs, but LocalExile's `AtlasPassives.Node.GraphId` and the [character allocation snapshots](https://github.com/LocalExile/LocalExile/blob/d8334e79d16c9d0c718442a7c5b05b6d2bd85b6c/Agents/docs/protocol/15-progression.md#2-the-passive-skill-tree) use 16-bit IDs. Verify the narrowest representation, reserved values, stock IDs and generated-node namespaces before selecting a range. `60000+` is not a reservation. Never derive a persistent node ID from a `.dat` row index, mod-list position, or collision probe over the current mod set.
- **No silent ID reuse.** Tombstone retired IDs and retain their keys. Reinstalling the same compatible node may restore its registered ID, not its old allocation. A semantic replacement needs an explicit migration, not just reuse of its name. Fail on ID exhaustion or stock collisions; never recompute the ledger from the current list of mods.
- **Uninstall rebuilds from stock plus the remaining declarations.** A removed mod's edits to surviving nodes disappear; other mods' surviving edits and IDs remain. Block removal if remaining mods have hard dependencies or unresolved references. Preview affected allocations and graph connectivity before activation. Never delete a ledger entry to simulate uninstall.
- **Server migration only.** Compare the active and candidate graphs. Migration must cover allocations made invalid by removed nodes, changed paths, altered requirements and lost point grants, not only IDs physically missing from the graph. Include dependent state such as masteries, tattoos and occupied sockets when supported; otherwise refuse the operation. Either reject the change with an impact report or apply an explicit transfer/refund to the correct tree, loadout and point pool. Unspending an allocation must not mint respec currency. Use a persisted migration ID and commit node/point changes together so retries cannot refund twice. If the server cannot safely load and migrate affected records, including offline characters and Atlas presets, block that deployment; do not ship automatic cleanup based on a client snapshot.
- **Recover a consistent generation.** Stage generation N+1 while N is intact. Activate under a server maintenance gate that excludes allocation writes and new sessions. Persist the transition, the active-generation pointer, and per-save migration progress so interrupted deployments can resume or recover before login. Keep the previous artifacts and a compatible save backup or reverse migration. Waypoint's current uninstall removes mod files before rebuilding its cache; do not use that path for graph packs. Remove old files only after a successful transition and when no longer needed for recovery.

## Compilation and activation

1. **Resolve:** collect declarations and exact base build identity; validate supported ops, schemas and dependencies. Read the active ledger without changing it.
2. **Compile:** apply verified graph/table adapters and stage any new IDs and placements. Emit the client graph/tables and server topology/catalog from one canonical candidate. Compose passive-table output with the normal DAT merge, but reserve all managed virtual paths and reject even higher-priority raw overrides for those paths.
3. **Verify and activate:** publish a manifest with base-build fingerprints, graph and table file hashes, ledger/row-map digests, and schema, compiler and effect contract versions. Stage client and server assets; switch to the candidate generation only after validation and the required server migration. The client must mount the matching bundle *before* its first graph/table read and verify the winning bytes, not just a hash string claimed by a cache file. A missing or mismatched manifest blocks admission to the graph-enabled ruleset before it sends custom IDs. A digest is a compatibility check, not proof of trusted client state; the server validates every allocation against its own active graph.

## Server effect extension points

Effects bind from namespaced keys to server-owned handlers when the deployment activates. A handler queries the authoritative allocation snapshot by key (the relevant Atlas preset or character/loadout); game events should not reparse graph patches or query the client.

- **Atlas:** Start with Gateway's existing [`GameEvents.MapOpening`](https://github.com/LocalExile/LocalExile/blob/d8334e79d16c9d0c718442a7c5b05b6d2bd85b6c/src/GameServer.Gateway/Modding/GameEvents.cs#L382-L391). Stock [`AtlasKeystoneMechanics.OnMapOpening`](https://github.com/LocalExile/LocalExile/blob/d8334e79d16c9d0c718442a7c5b05b6d2bd85b6c/Modules/Core/Game/Passive/AtlasKeystoneMechanics.cs#L96-L109) provides a precedent for reading the opening player's Atlas stats. Prototype a typed, keyed contribution from the map owner's active preset, without letting unrelated handlers overwrite the whole opening. A Mirage encounter may need a separate generation-stage hook; validate that handoff before promising encounter injection.
- **Character and Ascendancy:** start with a declarative stat contribution during server stat recomputation. Add typed lifecycle or gameplay events only where LocalExile can supply correct authority and timing. Recompute or remove the contribution when allocation, loadout, or graph generation changes. Confirm class and Ascendancy eligibility on the server.

Define stacking, precedence, and event timing per extension point. An unsupported gameplay hook fails validation instead of pretending to work because a node renders. Avoid arbitrary full-tree or native detours in content mods. No live graph hot reload in the first release.

## Implementation plan and acceptance gates

| Phase | Work and exit criteria |
| --- | --- |
| **0. Verify formats and lifecycles** | On `3.29.3d`, identify the actual Atlas, character, and Ascendancy graph/table dependencies and verify the existing codec against these fixtures (byte-identical for an unchanged baseline when supported); trace first asset load, node-ID widths, server allocation and storage domains, and map generation after `MapOpening`. If the server cannot honor new nodes, stop at an offline prototype and document the Gateway change needed. |
| **1. Registry and compiler** | Implement versioned manifests, keyed operations and claims, build adapters, deterministic layout, graph validation, digest, and diagnostics as offline tooling. Test stock behavior with no packs, input permutations, disjoint edits, same-field conflicts, optional dependencies, duplicate keys, deleted targets, graph integrity, reserved-ID collisions and slot exhaustion. Build dry-run output showing the final graph, ownership and migration impact before involving live saves. |
| **2. Atlas vertical slice** | On a disposable LocalExile deployment, install two independent packs targeting the same sector, allocate nodes, reconnect, and observe a Mirage-style server-side map effect. Demonstrate non-conflicting edits composing, conflicts rejecting without changing the live generation, early mounting, and rejection of missing, mismatched, tampered, or shadowed artifacts before gameplay. No production saves in this phase. |
| **3. Deployment and migration** | Exercise install, update, removal and reinstall with persisted allocations. Verify surviving IDs/positions, effect removal, correct refund or transfer exactly once across crash/retry, offline saves and all presets, point-pool conservation, dependent removals, and recovery of the previous generation. Gate stock-node removal behind proven migration. |
| **4. Character and Ascendancy** | Add validated character and existing-Ascendancy edits with a stat effect; prove class eligibility, separate point pools, connectivity, persistence/respec, and a shared table merge with Atlas. Qualify a whole custom Ascendancy separately: native selection, saved family/class identity, progression awards, reconnect, and removal or explicit conversion. Reject unsupported variants rather than encoding them as stock classes. Expand to additional gameplay hooks and builds only after qualifying each one. |
| **5. Mod-author release** | Ship the built-in API and tooling with ClientExtender. Document the minimum SDK range, manifests, compatibility patches, merge diagnostics and deployment procedure; publish sample packs and the C# builder. Verify that compatible packs need no extra dependency mod, unsupported SDK versions are rejected, and deployments without graph packs behave as before. |

## Questions for maintainers

1. Can the verified graph artifact be generated and mounted through the existing merge/deployment pipeline, or does LECE need a managed graph-asset registration point before first read?
2. Can Gateway expose allocation validation, distinct point pools, and a transactional migration path for both trees, including offline saves, without client-derived authority?
3. Which Atlas map-generation and character stat/gameplay extension points are stable enough to support? Who owns the build adapters and compatibility fixtures?
