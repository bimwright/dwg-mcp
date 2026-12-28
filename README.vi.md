<!-- mcp-name: io.github.bimwright/dwg-mcp -->

<p align="center">
  <img src="https://raw.githubusercontent.com/bimwright/.github/master/assets/logos/dwg-mcp.png" alt="dwg-mcp" width="160" />
</p>

<h1 align="center">dwg-mcp</h1>

<p align="center">
  Cổng Model Context Protocol (MCP) cục bộ cho Autodesk AutoCAD 2022-2027.
</p>

<p align="center">
  <a href="https://github.com/bimwright/dwg-mcp/actions/workflows/build.yml"><img src="https://github.com/bimwright/dwg-mcp/actions/workflows/build.yml/badge.svg" alt="build" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache%202.0-blue.svg" alt="license" /></a>
  <a href="#phiên-bản-hỗ-trợ"><img src="https://img.shields.io/badge/AutoCAD-2022--2027-186BFF" alt="AutoCAD 2022-2027" /></a>
  <a href="#công-cụ"><img src="https://img.shields.io/badge/MCP-84%20tools-6C47FF" alt="MCP 84 tools" /></a>
  <a href="https://github.com/bimwright/dwg-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/bimwright/dwg-mcp" alt="latest release" /></a>
  <a href="https://bimwright.dev"><img src="https://img.shields.io/badge/website-bimwright.dev-0B5FFF" alt="website: bimwright.dev" /></a>
</p>

<p align="center">
  <a href="README.md">English</a> | Tiếng Việt | <a href="README.zh-CN.md">简体中文</a> | <a href="README.ja.md">日本語</a>
</p>

## Tổng quan

`dwg-mcp` kết nối các AI client hỗ trợ MCP (Claude, Antigravity, Codex, Grok Build, Pi, OpenCode, Devin, Kilo, Hermes, OpenClaw và các stdio MCP client khác) trực tiếp tới phiên Autodesk AutoCAD 2022-2027 chạy trên máy bạn thông qua ObjectARX .NET API nguyên bản. Đọc và kiểm tra entity, layer, block, vẽ và chỉnh sửa hình học DWG, chụp góc nhìn, xuất DXF, cập nhật chú thích và chạy C# script hoàn toàn cục bộ không qua cloud.

| Hạng mục | Chi tiết |
|---|---|
| Ứng dụng host | Autodesk AutoCAD 2022-2027 (Windows) |
| Kiến trúc | MCP stdio server .NET 10 + plugin in-process theo từng năm AutoCAD |
| Kênh cục bộ | Loopback TCP (2022-2024) và Named Pipe (2025-2027), xác thực bằng token |
| Bề mặt công cụ | 84 công cụ có kiểu rõ ràng trên 10 toolset (60 mặc định), kèm C# scripting và ToolBaker |
| Kiểm soát an toàn | Chế độ `--read-only` (31 công cụ chỉ đọc), ghim PID/bản vẽ, batch nguyên tử, chặn LISP |
| Giao thức MCP | MCP stdio (Tools, Prompts, annotation phân quyền rõ ràng, ngân sách phản hồi) |
| Giấy phép | Apache-2.0 |

## Năng lực chính

| Nhóm | Khả năng thực hiện |
|---|---|
| Truy vấn và kiểm toán | Lập hồ sơ bản vẽ DWG lớn, chia vùng dày thành dải (`cluster_bands`), lọc và phân trang entity theo layer, loại hoặc hộp bao WCS. |
| Vẽ và chỉnh sửa | Tạo line, circle, arc, polyline, rectangle, ellipse, point, ảnh raster; di chuyển, xoay, scale, copy, offset, xóa hoặc chạy batch `atomic=true`. |
| Block, chú thích, kích thước | Liệt kê, chèn, phá vỡ và sửa thuộc tính block; tạo DBText, MText, MLeader, bảng và kích thước thẳng, nghiêng, bán kính, đường kính. |
| Quản lý bản vẽ và xuất file | Liệt kê bản vẽ gần đây và đang mở, mở hoặc chuyển bản vẽ, đọc/ghi biến hệ thống cho phép, lưu, purge có `dry_run` và xuất DXF. |
| Quan sát hình ảnh | Zoom toàn bản vẽ, vùng chọn hoặc đối tượng; chụp ảnh viewport nguyên bản bằng `CapturePreviewImage`, soi vùng con và khôi phục camera. |
| Xử lý text và Unicode | Gom cụm text theo không gian, chuẩn hóa font SHX sang `Bimwright_Unicode`, cân chiều cao chữ và cập nhật hàng loạt DBText/MText trong một transaction. |
| C# scripting và ToolBaker | Chạy đoạn C# Roslyn đồng bộ với dữ liệu JSON `data` tách biệt và kiểm tra biên dịch `compile_only`; đóng gói quy trình lặp thành baked tool. |
| Giao diện AutoCAD và lịch sử | Theo dõi activity toast (`MCPTOAST`), xem lịch sử phiên (`MCPHISTORY`), mở báo cáo có link `dwg:` nhảy tới đối tượng (`MCPREPORTS`) và lưu lịch sử SQLite theo bản vẽ. |

## Minh họa thực tế

[![Bản vẽ bố trí tổng thể ISO A1 dựng nguyên bản trên AutoCAD 2025 qua dwg-mcp: mặt bằng, mặt cắt A-A, chi tiết bản đế và mặt bích, bảng BOM native và khung tên BIMwright](.github/assets/showcase/autocad-engineering-sheet.png)](.github/assets/showcase/autocad-engineering-sheet.png)

*Bản vẽ ISO A1 nguyên bản trên AutoCAD 2025 (494 đối tượng native: block có thuộc tính, hatch, dim, bảng BOM native và logo gắn ảnh) dựng qua `dwg_send_code`, `dwg_attach_image` và `dwg_capture_view_image`. Nhấn vào ảnh để xem độ phân giải gốc (`3308 x 2337`).*

Đã kiểm chuẩn 78 công cụ trên AutoCAD 2025 ([bảng benchmark](docs/benchmarks/2026-11-23-autocad-2025.md)) và 220 lượt chạy thực tế trên bản vẽ thi công.

Một vài câu lệnh bạn có thể thử ngay:

- "Lập hồ sơ bản vẽ DWG này, liệt kê các layer nhiều đối tượng nhất trong model space và gửi báo cáo kèm link nhảy tới đối tượng."
- "Khảo sát ảnh hưởng của handle `7F5AD` và `7F5AE`, chuyển sang layer `A-NOTE` rồi đọc lại để xác nhận."
- "Chèn block `VALVE-CHECK` tại `(1200, 450)`, đặt thuộc tính tag `V-104` và chụp ảnh khu vực đó."
- "Tạo kích thước thẳng dọc các trục trên layer `A-DIM`, xem trước đối tượng thừa với `dry_run=true` và xuất bản vẽ sang DXF."

## Cài đặt nhanh

### Cách 1: Nhờ AI agent tự cài

Dán câu lệnh sau vào AI agent có quyền chạy terminal trên máy (Claude, Antigravity, Codex, Grok Build, Pi, OpenCode, Devin, Kilo, Hermes, OpenClaw, ...):

```text
Check the current version of AutoCAD in this PC and install the BIMwright dwg-mcp latest release for me
```

### Cách 2: Cài thủ công (Windows Setup hoặc PowerShell ZIP)

**Windows Setup (.exe, từ v2.6.1):** tải `DwgMcp.Setup-<tag>-win-x64.exe` từ [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest), đóng AutoCAD, chạy file, rồi chọn phiên bản AutoCAD và các ứng dụng AI cần kết nối. Không cần quyền quản trị. File chưa có chữ ký số, nên hãy đối chiếu với file `.sha256` nếu Windows hỏi lại trước khi chạy. Muốn gỡ, vào **Windows Settings -> Apps -> Installed apps -> dwg-mcp**.

**PowerShell Setup ZIP:**

1. **Tải bản phát hành mới nhất:** mở [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest), tải file `DwgMcp.Setup-<tag>-win-x64.zip` và giải nén.
2. **Chạy bộ cài:** đóng AutoCAD, mở PowerShell tại thư mục vừa giải nén, chạy thử với `-WhatIf` rồi cài thật:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -WhatIf
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

3. **Hoặc cài từ mã nguồn:** tải mã nguồn về, build và chạy script cài theo năm AutoCAD trên máy:

```powershell
git clone https://github.com/bimwright/dwg-mcp.git
cd dwg-mcp
dotnet build src/Bimwright.Dwg.sln
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Years 2024
```

**Kiểm tra:** khởi động lại AI client, mở một file DWG trong AutoCAD và yêu cầu agent chạy `dwg_get_drawing_info`.

Hướng dẫn đầy đủ (nâng cấp, gỡ cài, NuGet, Claude Desktop MCPB, cấu hình từng client): [docs/install.md](docs/install.md) | [docs/mcp-client-wiring.md](docs/mcp-client-wiring.md).

## Kiến trúc

```text
AI Client (Claude / Antigravity / Codex / Grok Build / Pi / OpenCode / ...)
  |  MCP qua stdio
  v
Bimwright.Dwg.Server (Gateway console .NET 10)
  |  Loopback TCP (2022-2024) hoặc Named Pipe (2025-2027) + token phiên
  v
Bimwright.Dwg.Plugin (Shell AutoCAD 2022-2027)
  |  Điều phối qua Application.Idle + Document.LockDocument()
  v
Autodesk AutoCAD .NET API (ObjectARX 2022-2027)
```

- Hai tiến trình cục bộ: server không tham chiếu SDK AutoCAD nên build và test được ngay cả khi máy chưa cài AutoCAD.
- An toàn luồng chính: `DwgApiExecutor` và `MainThreadExecutor` tuần tự hóa yêu cầu qua `Application.Idle` trước khi khóa tài liệu đang mở.
- Chi tiết luồng, phát hiện phiên bản, cô lập Roslyn và giao thức dây nối: [ARCHITECTURE.md](ARCHITECTURE.md).

## Phiên bản hỗ trợ

| Phiên bản | ObjectARX | Plugin TFM | Kênh truyền | Ghi chú |
|---|---|---|---|---|
| AutoCAD 2022-2024 | 24.1-24.3 | `net48` | Loopback TCP | Shell theo từng năm biên dịch từ cùng mã nguồn |
| AutoCAD 2025-2026 | 25.0-25.1 | `net8.0-windows` | Named Pipe | Tránh hộp thoại firewall loopback trên Windows |
| AutoCAD 2027 | 26.0 | `net10.0-windows` | Named Pipe | Đích .NET 10 nguyên bản |

Gói Setup ZIP phát hành đóng gói sẵn plugin cho đủ cả 6 phiên bản AutoCAD (`2022-2027`), đối chiếu qua `manifest.json`.

## Công cụ

| Toolset | Mặc định | Chỉ đọc | Số lượng | Ví dụ |
|---|---:|---:|---:|---|
| `query` | Có | 12 | 12 | `dwg_health`, `dwg_get_drawing_profile`, `dwg_query_entities`, `dwg_cluster_bands`, `dwg_inspect_lisp` |
| `modify` | Có | 0 | 21 | `dwg_create_layer`, `dwg_create_line`, `dwg_create_polyline`, `dwg_move_entities`, `dwg_erase_entities` |
| `meta` (`code`) | Có | 10 | 21 | `dwg_switch_target`, `dwg_open_drawing`, `dwg_survey_change_impact`, `dwg_batch_execute`, `dwg_send_code` |
| `view` | Có | 3 | 6 | `dwg_zoom_extents`, `dwg_zoom_to_entity`, `dwg_capture_view_image`, `dwg_inspect_view_region`, `dwg_restore_view` |
| `toolbaker` | Tùy chọn | 3 | 6 | `dwg_list_baked_tools`, `dwg_run_baked_tool`, `dwg_list_bake_suggestions`, `dwg_accept_bake_suggestion` |
| `annotation` | Tùy chọn | 0 | 4 | `dwg_create_text`, `dwg_create_mtext`, `dwg_create_leader`, `dwg_create_table` |
| `block` | Tùy chọn | 2 | 5 | `dwg_list_blocks`, `dwg_get_block_attributes`, `dwg_insert_block`, `dwg_set_block_attributes`, `dwg_explode_block` |
| `dimension` | Tùy chọn | 0 | 4 | `dwg_create_linear_dimension`, `dwg_create_aligned_dimension`, `dwg_create_radial_dimension`, `dwg_create_diameter_dimension` |
| `export` | Tùy chọn | 0 | 1 | `dwg_export_dxf` |
| `drawing` | Tùy chọn | 1 | 4 | `dwg_get_variables`, `dwg_set_system_variable`, `dwg_save_drawing`, `dwg_purge_drawing` |

Chạy mặc định bật 60 công cụ (25 công cụ chỉ đọc). `install.ps1` cài sẵn `"toolsets": ["all"]` với đủ 84 công cụ (31 công cụ chỉ đọc khi bật `--read-only`).
Danh mục đầy đủ 84 công cụ: [docs/tools.md](docs/tools.md). Benchmark: [docs/benchmarks/2026-11-23-autocad-2025.md](docs/benchmarks/2026-11-23-autocad-2025.md).

## An toàn và phân quyền

- Kênh truyền chỉ chạy cục bộ trên loopback và xác thực bằng token phiên CSPRNG 32 byte mỗi phiên.
- Bắt buộc xác nhận PID và bản vẽ đang mở trước khi ghi (`dwg_switch_target`).
- Cờ `--read-only` gỡ bỏ toàn bộ công cụ ghi và thực thi mã ngay lúc đăng ký.
- Các script AutoLISP do bên thứ ba tự viết trong quá khứ tiềm ẩn nhiều rủi ro bảo mật và tác dụng phụ khó kiểm soát, nên `dwg_run_lisp` luôn bị chặn hoàn toàn. Hãy dùng `dwg_inspect_lisp` để đọc tĩnh logic `.lsp` cũ mà không thực thi, rồi để AI agent viết lại có chủ đích bằng công cụ có kiểu hoặc C# đồng bộ có kiểm soát qua `dwg_send_code` (`--disable-send-code`, `MCPDISABLECODE`).
- Không duyệt wildcard rộng `mcp__dwg-mcp__*`; hãy dùng đúng danh sách 31 công cụ chỉ đọc đã có test đối chiếu tại [docs/safety.md](docs/safety.md).
- Chính sách chi tiết, auto mode, ngân sách phản hồi và nhật ký opt-in: [docs/safety.md](docs/safety.md) | [docs/configuration.md](docs/configuration.md).

## Tài liệu chi tiết

| Tài liệu | Nội dung |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | Mô hình tiến trình, luồng, phát hiện target, Roslyn scripting, giao thức |
| [AGENTS.md](AGENTS.md) | Hướng dẫn cài đặt và vận hành dành cho AI agent |
| [docs/install.md](docs/install.md) | Setup ZIP, nâng cấp, gỡ cài, NuGet, Claude Desktop MCPB, build từ nguồn |
| [docs/mcp-client-wiring.md](docs/mcp-client-wiring.md) | Cấu hình cho Claude, Antigravity, Codex, Grok Build, Pi, OpenCode, Devin, Kilo, Hermes, OpenClaw |
| [docs/tools.md](docs/tools.md) | Danh mục đầy đủ 84 công cụ MCP, phân trang không gian và chính sách đường dẫn |
| [docs/configuration.md](docs/configuration.md) | Cờ CLI, biến môi trường, ngân sách phản hồi, output artifact, nhật ký lời gọi |
| [docs/safety.md](docs/safety.md) | Ghim target, danh sách allowlist chỉ đọc, phân quyền, C# scripting, LISP, health |
| [PRIVACY.md](PRIVACY.md) | Không telemetry, cách tắt kiểm tra cập nhật GitHub, dữ liệu lưu cục bộ, ranh giới AI client |
| [docs/host-ui.md](docs/host-ui.md) | Activity toast, lịch sử phiên, cửa sổ Reports, lịch sử thay đổi theo bản vẽ |
| [docs/workflows.md](docs/workflows.md) | Quy trình rà soát bản vẽ lớn, chỉnh sửa an toàn, chuẩn hóa text Unicode và smoke test |
| [docs/benchmarks/2026-11-23-autocad-2025.md](docs/benchmarks/2026-11-23-autocad-2025.md) | Benchmark công khai đủ 78 công cụ trên AutoCAD 2025 |
| [CHANGELOG.md](CHANGELOG.md) | Lịch sử phiên bản và ghi chú phát hành |

Sự cố hoặc góp ý: https://bimwright.dev/feedback

## Hệ sinh thái bimwright

| Kho mã nguồn | Phạm vi | Giấy phép |
|---|---|---|
| [rvt-mcp](https://github.com/bimwright/rvt-mcp) | Cổng MCP cho Autodesk Revit 2022-2027 | Apache-2.0 |
| [dwg-mcp](https://github.com/bimwright/dwg-mcp) | Cổng MCP cho Autodesk AutoCAD 2022-2027 (kho hiện tại) | Apache-2.0 |
| [nwd-mcp](https://github.com/bimwright/nwd-mcp) | Cổng MCP cho Autodesk Navisworks Manage 2022-2027 | Apache-2.0 |
| [ipt-mcp](https://github.com/bimwright/ipt-mcp) | Cổng MCP cho Autodesk Inventor 2022-2027 | Apache-2.0 |
| [bim-wiki](https://github.com/bimwright/bim-wiki) | Kho tri thức BIM song ngữ (ISO 19650 và pháp lý BIM Việt Nam) | CC-BY-SA 4.0 |

## Giấy phép

[Apache License 2.0](LICENSE). Thông báo bên thứ ba: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Autodesk, AutoCAD và DWG là thương hiệu của Autodesk, Inc.; bimwright là dự án mã nguồn mở độc lập.
