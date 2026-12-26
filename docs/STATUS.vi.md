# Trạng thái hiện tại của TeamForge

**[v0.5.1-prealpha-wp5.1-r12](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r12) · 2026-12-26 UTC** — Bản phát hành thử nghiệm cho Windows; chưa được xác minh trên hai máy Windows vật lý. **FIELD BLOCKED**. [Exact Release Validation](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51951473831)

> Ghi chép trước đây (r11 trở về trước) ↓

**2026-12-25 UTC:** Cập nhật mã nguồn (không phải bản phát hành mới): #1615 giữ tệp Scene đã chia sẻ cho người tham gia sau nếu chỉ xóa bản cục bộ và Scene vẫn còn trong Hierarchy chung. #1569 giữ các thay đổi nhận được trong Play Mode riêng tư đối với đối tượng được tạo và lưu sau khi tham gia. Không phải gói mới hay xác minh trên hai PC vật lý. Giới hạn và bằng chứng: [STATUS](STATUS.md). FIELD BLOCKED.

**Mốc mã nguồn 2026-12-25 UTC (không phải bản phát hành mới):** phục hồi, chuyển đổi M5 và bàn giao Guest ([#1563](https://github.com/Eun-si123/teamforge-unity-collab/pull/1563), [#1566](https://github.com/Eun-si123/teamforge-unity-collab/pull/1566)) đã hợp nhất vào main; CI Unity và Windows liên quan đã đạt. Một số thao tác Prefab gốc, thêm/xóa Component và thay đổi bên trong phiên bản Prefab cũng đã được hợp nhất. Chưa xác minh tương thích mọi component/tài nguyên và chuyển đổi Unity đầy đủ trên hai PC vật lý. Các đoạn ghi ngày cũ là lịch sử; r11 không đổi, **FIELD BLOCKED**. [Bằng chứng](STATUS.md).

Cập nhật 25-12-2026: #1598 và #1602 đã được hợp nhất vào main. Kết nối đã thương lượng tính năng chia sẻ các giá trị Material/cài đặt được hỗ trợ, Scene Environment, việc tạo tài nguyên Unity YAML được hỗ trợ và thay đổi đã lưu của tệp Prefab/hoạt ảnh liên quan. Thông điệp tệp được mã hóa vẫn giới hạn 49.152 byte; tệp lớn hơn hoặc không được hỗ trợ chờ Project Baseline. Bảy ca được chỉ định trong mỗi ba lượt CI Editor thời gian thực đều đạt (21/21). Đây không phải xác minh mọi tài nguyên, biên dịch lại script thực tế, ZIP mới hay hai PC vật lý. [#1598](https://github.com/Eun-si123/teamforge-unity-collab/pull/1598) · [#1602](https://github.com/Eun-si123/teamforge-unity-collab/pull/1602) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51773504411).

[#1607](https://github.com/Eun-si123/teamforge-unity-collab/pull/1607) đã được hợp nhất vào main. Mở rộng chia sẻ phương tiện được hỗ trợ, di chuyển/đổi tên tài sản đủ điều kiện, chỉnh sửa Hierarchy thông thường và kết nối lại sau Play Mode hoặc biên dịch. Khi đồng thời đổi tên hoặc di chuyển, một chỉnh sửa có thể bị mất. [Unity CI trên main](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51793479092): 8/8 đạt. Xem giới hạn trong [STATUS tiếng Anh](STATUS.md); không phải bản phát hành mới hay xác minh trên hai PC vật lý.

Sau đó [#1608](https://github.com/Eun-si123/teamforge-unity-collab/pull/1608) được hợp nhất: chia sẻ Scene mới lưu được hỗ trợ, vẽ Tilemap, chuyển Scene và kết nối lại. [CI Unity của PR](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51807214393) đạt 8/8. Giới hạn kích thước và bản sửa lỗi xóa Scene cục bộ chưa hợp nhất có trong [STATUS tiếng Anh](STATUS.md). Chưa có gói mới hay kiểm chứng hai PC vật lý.

Trạng thái mã nguồn 2026-12-25 UTC: các PR sau đã được hợp nhất và cả tám kiểm tra Unity trên main đều đạt. Đã mở rộng hỗ trợ Tilemap, kết nối lại sau Play Mode, giữ các đối tượng còn lại khi xóa nhóm dùng chung và chia sẻ tài nguyên dữ liệu Unity được hỗ trợ khi lưu. Đây không phải gói mới hay xác minh trên hai PC vật lý. Xem [STATUS](STATUS.md). [#1609](https://github.com/Eun-si123/teamforge-unity-collab/pull/1609) · [#1610](https://github.com/Eun-si123/teamforge-unity-collab/pull/1610) · [Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51829849791)

**Xác minh thực địa trước khi phát hành:** Tệp ZIP r11 đã phát hành vượt qua kiểm tra tự động, nhưng chỉ dùng để xác minh phạm vi M1–M4 của chính r11. Gói này không có các bản sửa mã nguồn sau đó hoặc tính năng [đối chiếu chỉnh sửa trong Test Lab](TEST_LAB.md#compare-selected-edits-between-editors) mới hơn. Để kiểm tra cả tính năng đối chiếu trong một đợt, hãy đợi bản ứng viên Windows mới hơn có tính năng này và đã qua xác minh tệp ZIP, rồi dùng cùng bản ứng viên trên cả hai PC vật lý. Đối chiếu SHA-256 của tệp ZIP trên cả hai máy và làm theo [danh sách kiểm tra thực địa](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate): chỉnh sửa thông thường, lưu rồi mở lại, kết nối lại, khởi động lại Coordinator, và bảo toàn bản Active trước đó. Không gộp kết quả quan sát từ các bản ứng viên khác nhau. Trạng thái phát hành vẫn là **FIELD BLOCKED**.

**2026-12-12 UTC:** Cập nhật mã nguồn (không có trong r11). [#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) hỗ trợ tạo Capsule và Cylinder bằng thao tác gốc của Unity và Collider tương ứng. Kiểm thử tự động trên ba phiên bản Unity xác nhận thao tác tạo, dùng lại CapsuleCollider gốc và xoá dùng chung qua TeamForge. Chưa xác minh đầy đủ việc sửa, lưu rồi mở lại từng hình, mọi cách xoá gốc, dự án URP/HDRP thực tế hay hai máy vật lý. M5 vẫn chưa hoàn chỉnh: [#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) hiển thị các tài nguyên có thể đã được di chuyển trong bản xem trước của Host; [#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) cho Guest thấy số thay đổi cục bộ đã lưu nếu so sánh thành công. Nếu phát hiện tệp thay đổi trước khi kích hoạt, hệ thống giữ dự án cũ và yêu cầu xem xét lại. Chưa có tự động hợp nhất, đổi Baseline tại chỗ trong phiên M4 bền vững đang chạy, hay chia sẻ trực tiếp thao tác đặt Prefab bất kỳ. ZIP mới nhất vẫn là r11; trạng thái **FIELD BLOCKED**. Plugin cũ không hỗ trợ kiểu này sẽ không nhận trạng thái không tương thích.

[#1218](https://github.com/Eun-si123/teamforge-unity-collab/pull/1218) · [#1219](https://github.com/Eun-si123/teamforge-unity-collab/pull/1219): Chỉ trong mã nguồn main (không có trong r11): kiểm thử trên ba phiên bản Unity xác nhận bản sao của bốn hình cơ bản giữ nguyên trạng thái bất hoạt, các thiết lập Tag và Layer tích hợp được hỗ trợ, thiết lập Static và Collider. Không bao gồm thiết lập riêng của dự án hay hai PC vật lý. Kiểm thử đầu cuối với máy chủ dùng bản sao Cube đã chỉnh thiết lập; cả bốn hình đều được kiểm tra điều kiện chấp nhận.

**Mốc mã nguồn tiếp theo ngày 2026-12-11 (không phải bản phát hành):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) vẫn đang mở. Mã nguồn và kết quả kiểm thử hiện tại bao quát các quy trình riêng biệt sau:

| Thao tác thông thường trong Unity | Phạm vi hiện tại | Phạm vi đã xác minh |
| --- | --- | --- |
| Chỉnh sửa một instance Prefab đã lưu | Có thể chia sẻ thao tác đổi tên, ô bật/tắt và Tag/Layer/Static, đồng thời ghi lại dưới dạng ghi đè thuộc tính. Chỉ có thể đổi đối tượng cha, đổi thứ tự hoặc xóa gốc ngoài cùng mà không cần Unpack. Chưa bao gồm tạo instance mới bằng thao tác gốc của Unity, chỉnh sửa trong Prefab Mode hay khôi phục chỉnh sửa instance đang dở sau khi Editor gặp sự cố. | Kiểm thử EditMode [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) trên ba phiên bản Unity bao gồm đổi tên và ghi đè, từ chối thay đổi vị trí phân cấp của đối tượng bên trong, và áp dụng thao tác xóa khi đồng bộ bù, dù đối tượng con hay gốc đứng trước. |
| Xóa gốc Prefab đã lưu và được chia sẻ khi Guest đã thêm đối tượng con cục bộ | Khi áp dụng trực tiếp hoặc đồng bộ bù, TeamForge từ chối xóa trước khi các GameObject con được thêm cục bộ bị xóa theo. Thao tác bị chặn không được tự động thử lại và cơ chế này không bảo vệ mọi thay đổi chưa công bố đối với Component hoặc thuộc tính. | Kiểm thử EditMode [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) trên ba phiên bản Unity bao gồm cả hai đường xử lý khi không có Primitive Template Sync, cũng như thử lại sau khi đối tượng thêm cục bộ được xóa. |
| Chia sẻ Hierarchy lớn hoặc snapshot di chuyển cho người tham gia muộn | Các Editor đã thương lượng khả năng truyền nhiều phần có thể gửi dữ liệu khởi tạo Hierarchy và nhận snapshot Hierarchy hoặc Transform lớn hơn một thông điệp, trong các giới hạn riêng về số bản ghi và byte. Điều kiện tương thích và điều kiện tham gia của Collider vẫn riêng biệt; không bảo đảm mọi Scene lớn đều có thể tham gia. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): kiểm thử chuyển tiếp thông điệp trong Unity và kiểm thử tham gia muộn trên máy chủ; chưa kiểm thử toàn bộ Scene lớn với cặp Editor trên máy vật lý. |

Đây là mã nguồn trên `main` và kết quả kiểm thử tự động, không phải gói r11 đã cập nhật hay kết quả nghiệm thu thực tế mới trên hai PC. Mốc trước đó bên dưới ghi lại dung lượng cũ, không phải giới hạn Hierarchy truyền nhiều phần hiện tại.

> Cập nhật mã nguồn ngày 11-12-2026 (không phải bản phát hành mới): #1153 chia sẻ ô đánh dấu kích hoạt của GameObject giữa các Editor và giữ nó khi khôi phục bền vững; #1155 từ chối Editor Hierarchy cũ không thể biểu diễn đối tượng bị tắt. Với #1154 và #1157, một Scene đã lưu thực tế có tối đa 512 Box/SphereCollider có thể tham gia cộng tác Collider; trước đây khoảng 250 Collider hoặc khoảng 1.200 đối tượng được hiển thị đã bị từ chối. #1156 cho phép một Session chia sẻ thao tác di chuyển của khoảng 1.500 đối tượng khác nhau thay vì 512 và nâng điểm kiểm tra bền vững lên 8 MiB. Scene có hơn 2.048 GameObject vẫn chưa thể tham gia cộng tác Collider, vì đồng bộ Hierarchy chỉ chứa tối đa 2.048 đối tượng mỗi Session. Bằng chứng: chỉ có các kiểm thử Node và Unity CI với một Editor và các peer Node. Bản cập nhật này được ưu tiên hơn nội dung cũ bên dưới. Trạng thái vẫn là FIELD BLOCKED. [STATUS.md](STATUS.md)

> Cập nhật mã nguồn ngày 10-12-2026 (không phải bản phát hành mới): các ứng viên tích hợp M1–M5 #620 và #817 đã bị đóng mà không hợp nhất (05-12 và 08-12-2026), vì vậy main chưa có quá trình chuyển M4→M5 đang chạy; Coordinator đang chạy Session M4 lưu bền vẫn từ chối đổi Baseline trong phiên đó. Từ #1124 (hợp nhất ngày 10-12-2026), luồng Host Unity đóng gói trong main bật M1–M4 theo mặc định và khi xuất bản Baseline đã thay đổi sẽ chuyển kho Session trước đó vào thư mục lưu trữ mà không xóa gì; r11 chưa có thay đổi này và chưa có bằng chứng với hai Unity Editor hay PC thật. Không có gói mới kể từ r11 (21-11-2026) và không có thử nghiệm trên hai PC Windows thật kể từ r10 (04-11-2026). #1144 mở rộng luồng bật mặc định này: thao tác tạo Cube/Sphere dùng chung có thể sử dụng vật liệu mặc định của hệ thống kết xuất; kiểm thử dùng Scriptable Render Pipeline tối giản, không phải dự án URP hoặc HDRP thật, Cube/Sphere tạo dưới một đối tượng cha dùng chung sẽ được chia sẻ với layer của cha, giá trị Collider đến ±100.000 được chấp nhận, và Editor tự động tham gia cộng tác Collider sau khi kết nối với Scene đã lưu. Bản sao tạo bằng thao tác có sẵn của Unity mà material hoặc Collider khác với mặc định được hỗ trợ sẽ được giữ ở máy cục bộ, thay vì gửi sang các Editor khác dưới dạng đối tượng rỗng. Ở mốc này, các hình cơ bản khác, việc đặt phiên bản Prefab bằng công cụ có sẵn của Unity và chỉnh sửa nhiều Scene vẫn chưa được hỗ trợ. Bằng chứng: chỉ có Unity CI với một Editor và các peer Node. Bản cập nhật này được ưu tiên hơn nội dung cũ bên dưới. Trạng thái vẫn là FIELD BLOCKED. [STATUS.md](STATUS.md)

> Cập nhật mã nguồn ngày 26-11-2026 (không phải bản phát hành mới): #643 sửa lỗi lấy lại khóa Transform, #617 và #618 tăng cường xác minh bằng chứng thực tế. Cả ba PR đã hợp nhất vào main. r11 chứa M1–M4, gồm khôi phục SQLite tùy chọn, và đã vượt qua xác minh tự động ZIP chính xác; r10 không thay đổi. Kiểm thử tính năng mới trên hai Editor Windows vật lý, định danh ZIP đã cài đặt và kiểm thử tải kéo dài vẫn chưa thực hiện. M5 mới triển khai một phần: xem trước thay đổi đã lưu của Host #586 và duyệt cập nhật Guest có chữ ký #578. Tích hợp #620 vẫn là bản nháp chưa hợp nhất; chuyển đổi M4→M5 khi đang chạy và đồng bộ trực tiếp Prefab bất kỳ chưa hoàn tất. Cập nhật này được ưu tiên hơn bản dịch lịch sử bên dưới. Trạng thái: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Cập nhật mã nguồn ngày 22/11/2026 (không phải bản phát hành mới):** Các PR #578, #611, #610, #613 và #608 đã được hợp nhất vào main. #612 cũng đã được hợp nhất; #607 về chỉnh sửa gốc trong Unity vẫn là bản nháp. Đồng bộ Prefab bên ngoài theo thời gian thực và kiểm thử trên hai máy Windows thực tế vẫn chưa hoàn tất. Tệp ZIP r11 đã phát hành không thay đổi; trạng thái vẫn là **FIELD BLOCKED**. Xem [trạng thái tiếng Anh mới nhất](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Cách hoạt động](HOW_IT_WORKS.vi.md)

_Bản dịch xem trước này đã được đối chiếu với `STATUS.md` tiếng Anh chuẩn ngày 2026-11-20. Với bằng chứng chi tiết, Issues và quyết định hiện tại, bản tiếng Anh là nguồn chuẩn._

**Cập nhật mã nguồn 2026-11-20:** M4 (#572) đã hợp nhất khả năng khôi phục Session tùy chọn bằng SQLite. Thử nghiệm r9/r10 trên hai PC Windows thật cho cộng tác cơ bản và kết nối lại đã được thực hiện với báo cáo PASS; chưa kiểm tra M4. Gói r10 đã phát hành không thay đổi và trạng thái vẫn là **FIELD BLOCKED**.


> **Bản xem trước công khai sớm: không dùng TeamForge làm bản sao duy nhất hoặc cơ chế khôi phục duy nhất cho một Unity Project quan trọng.** Hãy giữ backup và ưu tiên Project thử nghiệm có thể bỏ đi.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Tóm tắt hiện tại

- Dòng sản phẩm: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Candidate mới nhất đã phát hành: `v0.5.1-prealpha-wp5.1-r12`
- Source commit r12: `a35100dda4658c1cda5e661834a64db4d7413629`
- Windows ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r12-win-x64.zip`
- SHA-256: `29e31f1400686a4007df0e70999cbb4e221be6ebaab5388e4df370ed35421063`
- Target: Windows x64
- Trạng thái sẵn sàng phát hành: **FIELD BLOCKED**
- Dòng Unity: `6000.3` (Editor thử nghiệm đã ghi nhận: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Tích hợp M1 trong mã nguồn: cùng chỉnh sửa Collider

M1 cần được bật rõ ràng trong mã nguồn và không nằm trong ZIP r10 đã phát hành. Nó chia sẻ trigger, center và size/radius của BoxCollider/SphereCollider trong Scene đã lưu, không phải Prefab, qua luồng thực tế: xác minh byte Scene/meta có chữ ký → Server Authority → WebSocket → Unity Editor. Sau lần tiếp nhận đầu tiên, chỉnh sửa liên tục khi chưa lưu dùng ledger của máy chủ, revision/history chung và khóa GameObject. Cửa sổ Collider Collaboration cung cấp Undo/Redo có điều kiện cho thay đổi của chính mình và hộp khôi phục để xem xét rồi chủ động gửi lại giá trị cục bộ chưa được xác nhận. Commit máy chủ, báo cáo áp dụng của Editor và lưu đĩa là các trạng thái riêng.

Bằng chứng có bốn giai đoạn. **Triển khai**: M1 đã được gộp vào main qua [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Kiểm chứng tự động**: các thử nghiệm Node WebSocket thực đã đạt. **Tích hợp Unity**: [CI cho mã nguồn chính xác](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) đã đạt cho chỉnh sửa Collider, Undo có điều kiện và kết nối lại bằng một Editor thực cùng peer Node trên ba phiên bản Unity; chạy Unity cục bộ trên Linux vẫn NOT RUN. **Gói và Windows thực tế**: thử nghiệm với hai Editor trên máy vật lý và gói mới vẫn **NOT RUN**. ZIP r10 đã phát hành không thay đổi, trạng thái vẫn **FIELD BLOCKED**. Thêm/xóa M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) cùng bản sửa tham gia muộn [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) đã được gộp vào main ngày 2026-11-18 dưới dạng tính năng mã nguồn phải bật thủ công, mặc định tắt. CI với một Editor thực và peer Node đã đạt ở ba phiên bản Unity; hai Editor trên máy vật lý và gói mới vẫn **NOT RUN**. Bản r10 đã phát hành không có M1/M2. Ngày 2026-11-19, M3 tạo/xóa Cube/Sphere tích hợp dùng chung đã được gộp vào main qua PR #569 dưới dạng tính năng mã nguồn phải bật thủ công. CI với Editor thực và peer Node đạt trên ba phiên bản Unity (40 kiểm tra PR). Hai Editor vật lý và gói mới vẫn NOT RUN; r10 đã phát hành không có M3, trạng thái FIELD BLOCKED.

Giới hạn: một Scene mỗi Session, 128 Session giữ trong bộ nhớ, 512 Collider/1536 thuộc tính và giá trị hữu hạn ±100/0–100. Trường chưa hỗ trợ vẫn chỉ ở cục bộ. Thêm/xóa Component, Prefab và xóa chủ sở hữu Collider đã tham gia hoặc đối tượng tổ tiên cần M2 và bị từ chối trong luồng M1 đang hoạt động. Người chỉnh sửa phải thương lượng và tham gia khả năng tương thích. Ledger vẫn trong bộ nhớ sau khi mọi peer ngắt kết nối nhưng **mất khi máy chủ khởi động lại nếu chưa bật M4**. Chế độ M4 tùy chọn đã hợp nhất lưu trạng thái Session được xác nhận vào SQLite. Hai Unity Editor, late join ba người, lưu/mở lại, tám Editor trong một giờ và đúng gói Windows vẫn là các kiểm chứng riêng chưa hoàn tất. M2/M3/M4 đã được hợp nhất vào mã nguồn; cần kiểm chứng riêng các tính năng mới trên thiết bị thật. Xem [STATUS tiếng Anh](STATUS.md) và [cấu hình](../server/README.md).

## Bản phát hành r8 và phạm vi bằng chứng

r8 được phát hành ngày 2026-10-10, bao gồm các bản sửa PR #209 về kiểm tra trạng thái Direct Seed, mở lại Existing-Active đã xác minh và từ chối thư mục gốc Project lồng nhau. Tệp ZIP đã phát hành vượt qua Windows Exact Release Validation (lần chạy 38019297086), nhưng **r8 chưa được kiểm thử trên hai máy Windows thực tế**; trạng thái vẫn là **FIELD BLOCKED**. Các kết quả r7 dưới đây chỉ là bằng chứng lịch sử, không chứng minh r8 hoạt động trên hai máy. PR #217 và #219 được hợp nhất sau đó nên không nằm trong ZIP r8.

## Giới hạn bằng chứng của r7

r7 được phát hành ngày 2026-10-03 từ commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a và sau đó vượt qua **Exact Release Validation** trên Windows. Quy trình tự động tải lại ZIP Release, xác minh SHA-256 và từng hash trong release manifest, giải nén mới vào path có ký tự tiếng Hàn và khoảng trắng từ một working directory khác, rồi xác minh Runtime/Node đóng gói, hành vi fail-closed của Launcher, Windows path resilience và junction thực.

Đây là **bằng chứng tự động cho đúng gói đã phát hành**. Trong lần thử vật lý sau đó với Host r6 và Guest r7 chính xác, Guest đã dùng lại managed root hiện có mà không gặp `destination_contains_unmanaged_content`; sau khi đổi profile LAN tin cậy của Host từ Public sang Private, luồng đã đi qua Publisher trust, Project receive và mở Unity đến khi người dùng báo TeamForge đã kết nối. Điều này vẫn chưa chứng minh exact r7 trên cả hai PC, onboarding UAC mới không nâng quyền, fallback cổng Seed hay Project identity recovery vật lý sau mất process bất thường. Vì vậy trạng thái vẫn là FIELD BLOCKED.

Bằng chứng vật lý r5 ngày 2026-08-31 vẫn hợp lệ cho các kịch bản thực sự đã chạy: reconnect, late join, receive/resume, long path, lock contention và Seed `5091`/transfer. Việc phát hành r7 không thay đổi bytes hay kết quả lịch sử của r5.

## Các trở ngại r7-on-Host tiếp theo và kiểm thử lại r8

Các thử nghiệm vật lý tiếp theo phát hiện `baseline_unavailable` khi Host vẫn hiển thị Ready nhưng không có Direct Project Peer có thể tìm thấy, `DirectoryNotFoundException` do path dài khi mở Project đã xác minh có sẵn. Việc xem xét Source cũng phát hiện nguy cơ UUID lồng nhau khi chọn thư mục của một Project làm Projects root.

PR #209 được hợp nhất vào `main` ngày 2026-10-08; các bản sửa **đã nằm trong ZIP r8 được phát hành**. r8 đạt Windows Exact Release Validation (run 38019297086), nhưng vẫn cần kiểm thử lại trên hai PC Windows thực: thu hồi Ready khi mất Direct Seed, mở lại Existing-Active qua đường dẫn ngắn và từ chối thư mục Project UUID làm Projects root. Nguyên nhân mất Seed ban đầu chưa được xác nhận. PASS mixed r6/r7 trước đó chỉ có giá trị trong phạm vi ban đầu; trạng thái vẫn là **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Phạm vi hiện tại

Presence, Selection, đồng bộ Transform, lock/ownership cơ bản, các thao tác Same-Scene Hierarchy được hỗ trợ, Project transfer P2P trực tiếp, UX chẩn đoán/phục hồi và Windows path resilience đã được triển khai hoặc đang ổn định hóa. r7 còn bao gồm Windows firewall onboarding post-r5, fallback khi Seed port bận/không khả dụng, Windows Project identity crash recovery, diagnostics bổ sung và feedback SceneView `TeamForge · Locked by <owner>`.

Đồng bộ Component/Inspector tổng quát, Prefab/Asset tổng quát và Internet NAT traversal/relay tự động vẫn chưa được hỗ trợ. M4 lưu Session bền vững tùy chọn đã có trong mã nguồn nhưng chưa được kiểm chứng trên hai Editor vật lý hay gói phát hành mới.

## Kiểm chứng vật lý còn lại

1. Kiểm tra SHA-256 trên cả hai máy rồi dùng cùng tệp ZIP r12 để thực hiện danh sách kiểm tra. [Test Lab](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)

### Ghi chép trước đây (r11 trở về trước)

Nếu dùng r11, danh sách này chỉ dành cho việc kiểm chứng riêng r11.

1. Giải nén mới **đúng r11** trên hai PC Windows và kiểm tra Firewall onboarding/UAC, rule giới hạn Private + `LocalSubnet` cùng lifecycle.
2. Tạo xung đột/không khả dụng cho Seed port ưu tiên; xác nhận endpoint thực sự được quảng bá sau fallback có thể truy cập, cùng Host Stop/Start và Fresh Guest transfer.
3. Mô phỏng mất process bất thường trong Project identity và xác nhận recovery an toàn, đồng thời identity mơ hồ/xung đột vẫn fail closed.
4. Chạy Fresh Host → Fresh Guest → Unity realtime smoke; kiểm tra feedback foreign-lock dễ hiểu và biến mất sau release/takeover.
5. Giữ #182 là theo dõi CI gián đoạn, không che bằng retry/skip; #79 tiếp tục theo dõi UX cho chuyển động SceneView tạm thời.

## Nguồn tham chiếu

Chi tiết capability, blocker và bằng chứng: [English STATUS](STATUS.md); lựa chọn chính xác: [`release-contract.json`](../release-contract.json); byte identity đã phát hành: [`builds/README.md`](../builds/README.md) và SHA-256 của GitHub Release.
