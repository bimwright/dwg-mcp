# Tool Reference (84 Tools)

Version 2.6.0 exposes **60 tools** at bare default startup (`query`, `modify`, `meta`, `view`) and **84 tools** when all toolsets are enabled (`--toolsets all`, seeded automatically by `install.ps1`). Under `--read-only`, bare default exposes **25 tools** and `--toolsets all --read-only` exposes **31 tools**.

MCP `2026-07-28` clients can run `dwg_get_drawing_profile`, `dwg_cluster_bands`, `dwg_translate_and_rewrite`, `dwg_collapse_and_rewrite`, `dwg_open_drawing`, `dwg_export_dxf` and `dwg_batch_execute` as MCP Tasks; other clients call them synchronously.

General CAD tools operate on the active document in the confirmed AutoCAD instance and identify entities by hexadecimal AutoCAD handles (for example `7F5AD`).

## 1. Query Toolset (12 tools, default-on, 12 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_health` | Yes | Host/runtime identity probe; offline by default, optional `check_updates=true` release check |
| `dwg_get_drawing_info` | Yes | Current drawing name, current layer, space/layout, and unit scalars |
| `dwg_get_drawing_profile` | Yes | Top-level counts for all spaces (default), `model`, or `layout:<name>` with snapshot checks and byte cap |
| `dwg_get_entity_properties` | Yes | Read properties of entities by hexadecimal handle |
| `dwg_list_layers` | Yes | List layers with color and lock/freeze/off flags |
| `dwg_query_entities` | Yes | Model-space query or opt-in spatial/projected paged reads with signed continuation cursor |
| `dwg_cluster_bands` | Yes | Partition dense regions into spatial strips/bands for bounded review of large drawings |
| `dwg_count_entities` | Yes | Count entities by type, layer, color, optional WCS `bbox`, and named space |
| `dwg_select_by_layer` | Yes | Return model-space entity handle list for one layer without changing pickfirst selection |
| `dwg_select_by_type` | Yes | Return model-space entity handle list for one entity type without changing pickfirst selection |
| `dwg_get_selected_texts` | Yes | Pickfirst text clusters for writeback, or explicit `handles`/`bbox` sources for bounded read-only cluster pages |
| `dwg_inspect_lisp` | Yes | Local static triage of `.lsp` files or inline AutoLISP; never executes LISP |

## 2. Modify Toolset (21 tools, default-on, 0 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_create_layer` | No | Ensure a layer exists without overwriting existing layer properties |
| `dwg_create_line` | No | Create a line in the current drawing space |
| `dwg_create_circle` | No | Create a circle in the current drawing space |
| `dwg_create_point` | No | Create a point and return its hex handle |
| `dwg_create_polyline` | No | Create a lightweight polyline from vertices |
| `dwg_create_rectangle` | No | Create a rectangle polyline |
| `dwg_create_arc` | No | Create an arc |
| `dwg_create_ellipse` | No | Create an ellipse |
| `dwg_attach_image` | No | Link a local PNG, JPG, TIFF, or BMP at a target insertion point, size, rotation, layer, and draw order |
| `dwg_change_layer` | No | Move entities by hex handle to another layer |
| `dwg_change_color` | No | Change entity color by AutoCAD color index |
| `dwg_move_entities` | No | Move entities by displacement vector |
| `dwg_rotate_entities` | No | Rotate entities around a base point |
| `dwg_scale_entities` | No | Scale entities around a base point |
| `dwg_copy_entities` | No | Copy entities and return copied handles |
| `dwg_erase_entities` | No | Erase entities by hex handle |
| `dwg_offset_entities` | No | Offset curve entities and return generated handles |
| `dwg_update_texts` | No | Update text values by handle in one transaction |
| `dwg_translate_and_rewrite` | No | Rewrite clustered text in place: anchor, cleanup, MText upgrade, Unicode font, height fit |
| `dwg_apply_unicode_style` | No | Ensure `Bimwright_Unicode` style exists and apply to target text entities |
| `dwg_collapse_and_rewrite` | No | Low-level text rewrite primitive with explicit geometric control |

## 3. Meta and Code Toolset (21 tools, default-on, 10 read-only)

`code` is a legacy opt-in alias for `dwg_send_code`, `dwg_run_lisp` and the three code module tools, which are already included in `meta` by default.

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_list_available_targets` | Yes | List running AutoCAD instances with PID, target ID, and process start time |
| `dwg_get_current_target` | Yes | Report current binding state, generation, PID, and confirmed drawing |
| `dwg_switch_target` | No | Bind and verify an AutoCAD instance and active drawing; excluded in `--read-only` |
| `dwg_list_recent_drawings` | Yes | List up to 50 recent `.dwg` entries from the connected AutoCAD's MRU list (works with no drawing open) |
| `dwg_open_drawing` | No | Open an absolute `.dwg` path (optionally file read-only; default timeout 600s; standalone only) |
| `dwg_list_open_documents` | Yes | List open drawings in the bound AutoCAD process |
| `dwg_activate_document` | No | Switch active drawing in the bound AutoCAD process (confirm new `document_id` before writing) |
| `dwg_report_task_result` | Yes | Save a finished task report with clickable `dwg:<handle>` links for the AutoCAD Reports window |
| `dwg_get_report_history` | Yes | Read saved agent task reports from disk, including after AutoCAD closes |
| `dwg_record_change` | No | Attach a user-supplied goal and reason to 1-100 stored `call_ids` in per-drawing SQLite history |
| `dwg_get_change_records` | Yes | Query per-drawing change history newest first by handle and UTC range |
| `dwg_get_workflow` | Yes | Read a bundled workflow (`dwg-translate-text`, `dwg-review-large-drawing`, `dwg-safe-edit`, `dwg-rebind-shared-report`) or a saved user skill; without a name, list them. For clients without MCP Skills |
| `dwg_save_skill` | No | Save a Markdown user skill to local storage; served after the bundled skills in MCP Skills and `dwg_get_workflow`. Bundled skills cannot be overwritten; excluded in `--read-only` |
| `dwg_delete_skill` | No | Delete a saved user skill from local storage; bundled skills cannot be deleted; excluded in `--read-only` |
| `dwg_survey_change_impact` | Yes | Inspect 1-50 hex handles for owner, layer state, and block definition relationships before editing |
| `dwg_batch_execute` | No | Run up to 20 sequential commands (stops at the first failure by default; optional `continue_on_error=true` or single-transaction `atomic=true`) |
| `dwg_send_code` | No | Execute synchronous Roslyn C# on the AutoCAD .NET API (`data`, `compile_only`, `result_contract="task_v1"`, saved `modules`) |
| `dwg_list_code_modules` | Yes | List saved C# helper modules (hash, requires, signatures, dependency status, optional source) from local storage |
| `dwg_save_code_module` | No | Save or replace a C# helper module after a compile-only check on the pinned AutoCAD; optional `expected_hash`; removed with `dwg_send_code` |
| `dwg_delete_code_module` | No | Delete a saved C# helper module; optional `expected_hash`; refused while another module requires it; removed with `dwg_send_code` |
| `dwg_run_lisp` | No | Compatibility refusal endpoint; always returns `lisp_execution_blocked` |

## 4. View Toolset (6 tools, default-on, 3 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_zoom_extents` | Yes | Zoom active viewport to drawing extents |
| `dwg_zoom_window` | Yes | Zoom active viewport to two corner points |
| `dwg_zoom_to_entity` | Yes | Zoom active viewport to one entity by hex handle |
| `dwg_capture_view_image` | No | Capture drawing graphics via `Document.CapturePreviewImage` with inline image (`include_image=true` by default) and camera metadata |
| `dwg_inspect_view_region` | No | Zoom to a normalized sub-rectangle of a prior capture, regenerate, and return a fresh inline image |
| `dwg_restore_view` | No | Restore an earlier capture's camera and return a fresh inline image |

## 5. ToolBaker Toolset (6 tools, optional, 3 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_list_baked_tools` | Yes | List accepted baked tools from server-owned SQLite (`bake.db`) |
| `dwg_list_bake_suggestions` | Yes | List repeated-workflow bake suggestions |
| `dwg_create_bake_issue_draft` | Yes | Generate a GitHub issue draft for a bake suggestion without submitting it |
| `dwg_run_baked_tool` | No | Execute an accepted baked tool by name |
| `dwg_accept_bake_suggestion` | No | Validate, smoke-test, and accept a bake suggestion |
| `dwg_dismiss_bake_suggestion` | No | Dismiss or suppress a bake suggestion |

## 6. Annotation Toolset (4 tools, optional, 0 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_create_text` | No | Create single-line DBText with height, rotation, and properties |
| `dwg_create_mtext` | No | Create multi-line MText with formatting and width |
| `dwg_create_leader` | No | Create a multileader (MLeader) with optional text |
| `dwg_create_table` | No | Create an AutoCAD table with row/column text contents |

## 7. Block Toolset (5 tools, optional, 2 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_list_blocks` | Yes | List block definitions in the current drawing |
| `dwg_get_block_attributes` | Yes | Read attributes of a block reference by handle |
| `dwg_insert_block` | No | Insert a block reference from the drawing or an external DWG path |
| `dwg_set_block_attributes` | No | Update attributes on a block reference by handle |
| `dwg_explode_block` | No | Explode a block reference and return handles of generated entities |

## 8. Dimension Toolset (4 tools, optional, 0 read-only)

Angular dimensions are deferred and not included in this release.

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_create_linear_dimension` | No | Create a rotated linear dimension |
| `dwg_create_aligned_dimension` | No | Create an aligned dimension between two points |
| `dwg_create_radial_dimension` | No | Create a radial dimension for a circle or arc |
| `dwg_create_diameter_dimension` | No | Create a diameter dimension for a circle or arc |

## 9. Export Toolset (1 tool, optional, 0 read-only)

`dwg_export_pdf` and `dwg_export_image` remain deferred.

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_export_dxf` | No | Export the active drawing to a `.dxf` file (guarded by output path policy) |

## 10. Drawing Toolset (4 tools, optional, 1 read-only)

| Tool | Read-only | Purpose |
|---|---:|---|
| `dwg_get_variables` | Yes | Read allowlisted drawing system variables (`CLAYER`, `INSUNITS`, `LUNITS`, `DIMSCALE`, `TEXTSIZE`, `OSMODE`, `ORTHOMODE`) |
| `dwg_set_system_variable` | No | Set an allowlisted drawing system variable |
| `dwg_save_drawing` | No | Save the active drawing (in-place requires `confirm=true`; explicit `output_path` uses path policy) |
| `dwg_purge_drawing` | No | Purge unused named objects (supports `dry_run=true`; actual purge requires `confirm=true`) |

## Key Query, Text, Session, and Output Contracts

- **Type aliases:** Entity type filters match exact managed names ignoring case plus `TEXT` (`DBText`), `INSERT` (`BlockReference`), and `LWPOLYLINE` (`Polyline`). Bare uppercase `POLYLINE` is refused because its DXF meaning is ambiguous; use `Polyline`, `LWPOLYLINE`, `Polyline2d`, or `Polyline3d`.
- **Spatial and paged entity reads:** Passing `paged=true`, `bbox` (`{"min":[x,y,z],"max":[x,y,z]}` in WCS drawing units), `bbox_mode` (`intersects` or `contains`), `space` (`model` or `layout:<name>`), `fields`, `cursor`, or `max_output_bytes` (default `16384`, range `4096-65536`) switches `dwg_query_entities` into signed cursor paging. Follow `output.next_calls` and do not combine `include_geometry=true` with `fields`.
- **Source-based text reads:** Passing `handles` (up to 5000 hex handles) or `bbox` to `dwg_get_selected_texts` returns `read_only=true`, `writeback_ready=false` paged clusters (limit 5000 records / 8 MiB UTF-8 text). Use `dwg_update_texts` for per-handle edits; `dwg_translate_and_rewrite` requires a manual-selection read.
- **Drawing session tools:** `dwg_list_recent_drawings` reads the connected AutoCAD year's HKCU MRU list. `dwg_open_drawing` accepts an absolute `.dwg` path on the AutoCAD machine (`timeout_seconds` 1-900, default 600), requires `SDI=0`, and runs standalone (refused inside batches). Timeouts do not cancel an Open already running.
- **Visual reading:** `dwg_capture_view_image`, `dwg_inspect_view_region`, and `dwg_restore_view` use `Document.CapturePreviewImage` (8 MiB inline image limit; pass `include_image=false` on `dwg_capture_view_image` to return metadata only; 30-minute / 64-capture source history per AutoCAD process). Generated captures under `%LOCALAPPDATA%\Bimwright\dwg-mcp\captures\` are retained for 30 days / 200 MB; caller-named paths are never auto-deleted.
- **Output path policy:** File-writing tools require absolute paths, enforce matching extensions, refuse overwriting existing files unless `overwrite_existing=true`, and refuse writing into a repository root unless `allow_repo_output=true`.

## Migration From 0.1.x Tool Names

| 0.1.x MCP name | Current MCP name |
|---|---|
| `get_selected_texts` | `dwg_get_selected_texts` |
| `update_texts` | `dwg_update_texts` |
| `translate_and_rewrite` | `dwg_translate_and_rewrite` |
| `apply_unicode_style` | `dwg_apply_unicode_style` |
| `collapse_and_rewrite` | `dwg_collapse_and_rewrite` |
| `send_code` | `dwg_send_code` |
| `run_lisp` | `dwg_run_lisp` |
