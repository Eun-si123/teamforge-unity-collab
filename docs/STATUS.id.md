# Status TeamForge saat ini

**2026-12-12 UTC:** Pembaruan kode sumber (tidak termasuk dalam r11). [#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) menambahkan pembuatan Capsule dan Cylinder dengan cara bawaan Unity serta dukungan Collider terkait. Uji otomatis di tiga versi Unity memeriksa pembuatan, penggunaan CapsuleCollider asli, dan penghapusan bersama melalui TeamForge. Belum ada verifikasi alur lengkap edit–simpan–buka ulang tiap bentuk, semua cara penghapusan bawaan, proyek URP/HDRP nyata, atau dua PC fisik. M5 masih sebagian: [#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) menampilkan kemungkinan perpindahan aset dalam pratinjau Host; [#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) menunjukkan jumlah perubahan lokal yang sudah disimpan kepada Guest jika perbandingan berhasil. Bila pemeriksaan sebelum aktivasi mendeteksi perubahan file, proyek lama dipertahankan dan perlu ditinjau kembali. Tidak ada penggabungan otomatis, penggantian Baseline langsung pada sesi M4 persisten yang sedang berjalan, atau berbagi penempatan Prefab umum secara langsung. ZIP terbaru tetap r11 dan statusnya **FIELD BLOCKED**. Plugin lama yang tidak mendukung tipe tersebut tidak menerima keadaan yang tidak kompatibel.

**Checkpoint sumber lanjutan 2026-12-11 (bukan rilis):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) masih terbuka. Kode sumber dan hasil pengujian saat ini mencakup alur kerja berikut:

| Tindakan Unity biasa | Cakupan saat ini | Batas yang telah diverifikasi |
| --- | --- | --- |
| Mengedit instans Prefab tersimpan yang sudah ada | Nama, kotak centang aktif, serta Tag/Layer/Static dapat dibagikan dan dicatat sebagai penggantian properti. Hanya root terluar yang dapat dipindahkan ke induk lain, diurutkan ulang, atau dihapus tanpa membongkar instans. Pembuatan instans baru secara native, pengeditan dalam Prefab Mode, dan pemulihan pengeditan instans yang masih berlangsung setelah Editor mengalami crash tidak termasuk. | Pengujian EditMode [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) pada tiga versi Unity mencakup perubahan nama dan pencatatan penggantian, penolakan perubahan penempatan objek di dalam instans, serta penghapusan saat mengejar ketertinggalan, baik anak maupun root yang muncul lebih dahulu. |
| Menghapus root Prefab tersimpan yang dibagikan setelah Guest menambahkan anak lokal | TeamForge menolak penghapusan sebelum GameObject anak yang ditambahkan secara lokal ikut terhapus, baik saat penerapan langsung maupun saat mengejar ketertinggalan. Operasi yang terblokir tidak otomatis dicoba ulang, dan tidak semua perubahan Component atau properti yang belum dipublikasikan terlindungi. | Pengujian EditMode [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) pada tiga versi Unity mencakup kedua jalur tanpa Primitive Template Sync serta percobaan ulang setelah penambahan lokal dihapus. |
| Berbagi Hierarchy besar atau snapshot pergerakan untuk peserta yang terlambat bergabung | Editor yang telah menegosiasikan kemampuan pengiriman dalam beberapa bagian dapat mengirim seed Hierarchy dan menerima snapshot Hierarchy atau Transform yang melebihi satu pesan, dengan batas jumlah entri dan byte yang terpisah. Kompatibilitas dan syarat partisipasi Collider tetap terpisah; tidak ada jaminan setiap Scene besar dapat bergabung. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): pengujian penerusan pesan di Unity dan pengujian bergabung terlambat di server; belum ada pengujian Scene besar secara menyeluruh dengan dua Editor pada perangkat fisik. |

Ini adalah hasil otomatis dan status kode sumber di `main`, bukan paket r11 yang diperbarui atau hasil penerimaan lapangan baru dengan dua PC. Checkpoint sebelumnya di bawah ini mencatat kapasitas lama, bukan batas Hierarchy saat ini dengan pengiriman dalam beberapa bagian.

> Pembaruan kode 11-12-2026 (bukan rilis baru): #1153 membagikan kotak centang aktif GameObject antar-Editor dan mempertahankannya saat pemulihan tahan lama; #1155 menolak Editor Hierarchy lama yang tidak dapat merepresentasikan objek nonaktif. Dengan #1154 dan #1157, Scene tersimpan nyata dengan hingga 512 Box/SphereCollider dapat bergabung dalam kolaborasi Collider; sebelumnya sekitar 250 Collider atau sekitar 1.200 objek yang dirender sudah ditolak. #1156 memungkinkan satu Session membagikan perpindahan sekitar 1.500 objek berbeda alih-alih 512 dan menaikkan checkpoint tahan lama menjadi 8 MiB. Scene dengan lebih dari 2.048 GameObject masih belum dapat bergabung dalam kolaborasi Collider, karena sinkronisasi Hierarchy menampung paling banyak 2.048 per Session. Bukti: hanya uji Node dan Unity CI dengan satu Editor dan peer Node. Pembaruan ini menggantikan teks lama di bawah. Status tetap FIELD BLOCKED. [STATUS.md](STATUS.md)

> Pembaruan kode 10-12-2026 (bukan rilis baru): kandidat integrasi M1–M5 #620 dan #817 ditutup tanpa digabungkan (05-12 dan 08-12-2026), sehingga main belum memiliki transisi M4→M5 yang berjalan; Coordinator yang sedang menjalankan Session M4 persisten tetap menolak perubahan Baseline tanpa menghentikan sesi. Sejak #1124 (digabungkan 10-12-2026), alur Host Unity terpaket di main mengaktifkan M1–M4 secara bawaan dan, saat menerbitkan Baseline yang berubah, memindahkan penyimpanan Session sebelumnya ke arsip tanpa menghapus apa pun; r11 belum memuat perubahan ini, dan belum ada bukti dengan dua Unity Editor atau PC fisik. Tidak ada paket baru sejak r11 (21-11-2026) dan tidak ada uji dua PC Windows fisik sejak r10 (04-11-2026). #1144 memperluas alur yang aktif secara bawaan ini: pembuatan Cube/Sphere bersama kini juga berfungsi di proyek URP dan HDRP, Cube/Sphere yang dibuat di bawah induk bersama ikut dibagikan dengan layer induknya, nilai Collider hingga ±100.000 diterima, dan Editor otomatis bergabung ke kolaborasi Collider setelah terhubung dengan Scene yang sudah disimpan. Salinan yang dibuat di Unity dengan material atau Collider yang berbeda dari nilai bawaan yang didukung tetap disimpan secara lokal, bukan dikirim sebagai objek kosong ke Editor lain. Pada tahap itu, bentuk primitif lain, penempatan instans Prefab melalui fitur bawaan Unity, dan pengeditan beberapa Scene belum didukung. Bukti: hanya Unity CI dengan satu Editor dan peer Node. Pembaruan ini menggantikan teks lama di bawah. Status tetap FIELD BLOCKED. [STATUS.md](STATUS.md)

> Pembaruan kode 26-11-2026 (bukan rilis baru): #643 memperbaiki pengambilan kembali kunci Transform; #617 dan #618 memperkuat validasi bukti fisik. Ketiganya telah digabung ke main. r11 memuat M1–M4, termasuk pemulihan SQLite opsional, dan lulus validasi otomatis ZIP yang tepat; r10 tidak berubah. Pengujian fitur baru pada dua Editor Windows fisik, identitas ZIP terpasang, dan pengujian beban jangka panjang belum dilakukan. M5 baru sebagian: pratinjau perubahan tersimpan Host #586 dan peninjauan pembaruan Guest bertanda tangan #578. Integrasi #620 masih draf belum digabung; perpindahan M4→M5 saat berjalan dan sinkronisasi langsung Prefab sembarang belum selesai. Pembaruan ini mengungguli terjemahan historis di bawah. Status: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Pembaruan kode sumber 22-11-2026 (bukan rilis baru):** PR #578, #611, #610, #613, dan #608 sudah digabungkan ke main. #612 juga telah digabungkan, sedangkan #607 untuk penyuntingan bawaan Unity masih berstatus draf. Sinkronisasi Prefab eksternal secara real-time dan pengujian dengan dua PC Windows fisik belum selesai. ZIP r11 yang dirilis tidak berubah; status tetap **FIELD BLOCKED**. Lihat [status terkini dalam bahasa Inggris](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Cara kerja](HOW_IT_WORKS.id.md)

_Terjemahan pratinjau ini telah dibandingkan dengan dokumen kanonis bahasa Inggris `STATUS.md` versi 2026-11-20. Untuk bukti rinci, Issues, dan keputusan terbaru, versi bahasa Inggris tetap menjadi acuan._

**Pembaruan kode 2026-11-20:** M4 (#572) telah digabung untuk pemulihan Session opsional melalui SQLite. Uji r9/r10 menggunakan dua PC Windows sungguhan untuk kolaborasi dasar dan koneksi ulang sudah dilakukan dengan laporan PASS; uji itu belum mencakup M4. Paket r10 tidak berubah dan kesiapan rilis tetap **FIELD BLOCKED**.


> **Pratinjau publik awal: jangan gunakan TeamForge sebagai satu-satunya salinan atau satu-satunya mekanisme pemulihan untuk Unity Project penting.** Tetap simpan backup dan sebaiknya gunakan Project uji yang boleh dibuang.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Ringkasan saat ini

- Lini produk: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Kandidat terbaru yang dipublikasikan: `v0.5.1-prealpha-wp5.1-r11`
- Source commit r11: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- ZIP Windows: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Target: Windows x64
- Kesiapan release: **FIELD BLOCKED**
- Lini Unity: `6000.3` (Editor pengujian tercatat: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Integrasi M1 dalam kode sumber: penyuntingan Collider bersama

M1 harus diaktifkan secara eksplisit dalam sumber dan tidak termasuk ZIP r10 yang dipublikasikan. Fitur ini membagikan trigger, center, dan size/radius BoxCollider/SphereCollider pada Scene tersimpan tanpa Prefab melalui jalur nyata: verifikasi byte Scene/meta bertanda tangan → Server Authority → WebSocket → Unity Editor. Setelah penerimaan awal, penyuntingan berulang tanpa menyimpan memakai ledger server, revision/history bersama, dan lock GameObject. Jendela Collider Collaboration menyediakan Undo/Redo bersyarat untuk perubahan sendiri dan kotak pemulihan untuk meninjau lalu mengirim ulang nilai lokal yang belum dikonfirmasi secara eksplisit. Commit server, laporan penerapan Editor, dan penyimpanan disk adalah status terpisah.

Bukti dibagi menjadi empat tahap. **Implementasi**: M1 sudah digabung ke main melalui [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Validasi otomatis**: pengujian Node WebSocket nyata telah lulus. **Integrasi Unity**: [CI untuk sumber yang tepat](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) meluluskan perubahan Collider, Undo bersyarat, dan sambungan ulang dengan satu Editor asli dan peer Node pada tiga versi Unity; Unity lokal di Linux masih NOT RUN. **Paket dan Windows fisik**: dua Editor fisik dan paket baru masih **NOT RUN**. ZIP r10 yang diterbitkan tidak berubah, status tetap **FIELD BLOCKED**. Penambahan/penghapusan M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) dan perbaikan late join [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) sudah digabung ke main pada 2026-11-18 sebagai fitur sumber opt-in yang mati secara default. CI dengan satu Editor nyata dan peer Node lulus pada tiga versi Unity; dua Editor fisik dan paket baru masih **NOT RUN**. R10 yang diterbitkan tidak mencakup M1/M2. Pada 2026-11-19, M3 pembuatan/penghapusan Cube/Sphere bawaan bersama digabung ke main melalui PR #569 sebagai fitur sumber opt-in. CI Editor nyata dan peer Node lulus di tiga versi Unity (40 pemeriksaan PR). Dua Editor fisik dan paket baru masih NOT RUN; r10 terbit tidak menyertakan M3, status FIELD BLOCKED.

Batas: satu Scene per Session, 128 Session disimpan dalam memori, 512 Collider/1536 properti, dan nilai berhingga ±100/0–100. Field yang tidak didukung tetap lokal. Penambahan/penghapusan Component, Prefab, serta penghapusan pemilik Collider yang diterima atau leluhurnya memerlukan M2 dan ditolak pada jalur M1 aktif. Penyunting harus menegosiasikan dan bergabung dengan kemampuan yang kompatibel. Ledger tetap di memori setelah semua peer terputus, namun **hilang saat server dimulai ulang jika mode M4 tidak diaktifkan**. Mode M4 opsional yang kini digabung menyimpan status Session yang telah dikonfirmasi ke SQLite. Dua Unity Editor, late join tiga orang, simpan/buka ulang, delapan Editor selama satu jam, dan artefak Windows persis tetap memerlukan validasi terpisah. M2/M3/M4 sekarang telah digabung ke kode sumber; pengujian perangkat fisik untuk fitur baru tetap terpisah. Lihat [STATUS bahasa Inggris](STATUS.md) dan [konfigurasi](../server/README.md).

## Rilis r8 dan batas bukti

r8 dirilis pada 2026-10-10 dan mencakup perbaikan PR #209 untuk kesehatan Direct Seed, peluncuran Existing-Active yang terverifikasi, serta penolakan akar proyek bertingkat. ZIP yang diterbitkan lulus Windows Exact Release Validation (run 38019297086), tetapi **r8 belum diuji secara fisik pada dua PC Windows**; status tetap **FIELD BLOCKED**. Hasil r7 di bawah adalah bukti historis, bukan bukti uji lapangan r8. PR #217 dan #219 digabungkan setelah r8 dibuat sehingga tidak ada di ZIP r8.

## Batas bukti r7

r7 dipublikasikan pada 2026-10-03 dari commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a lalu lulus **Exact Release Validation** Windows. Otomasi mengunduh ulang ZIP Release, memverifikasi SHA-256 dan setiap hash pada release manifest, melakukan ekstraksi baru ke path yang memuat karakter Korea dan spasi dari working directory lain, lalu memverifikasi Runtime/Node terpaket, perilaku fail-closed Launcher, Windows path resilience, dan junction nyata.

Ini adalah **bukti otomatis untuk paket yang persis dipublikasikan**. Pada uji fisik berikutnya dengan Host r6 dan Guest r7 exact, Guest memakai kembali managed root lama tanpa `destination_contains_unmanaged_content`; setelah profil LAN tepercaya Host diubah dari Public ke Private, alur berlanjut melalui Publisher trust, Project receive, dan pembukaan Unity sampai pengguna melaporkan TeamForge tersambung. Ini masih belum membuktikan exact r7 pada kedua PC, onboarding UAC baru tanpa elevasi, fallback port Seed, atau pemulihan Project identity fisik setelah kehilangan process abnormal. Karena itu status tetap FIELD BLOCKED.

Bukti fisik r5 pada 2026-08-31 tetap berlaku untuk skenario yang benar-benar dijalankan saat itu: reconnect, late join, receive/resume, long path, lock contention, serta Seed `5091`/transfer. Publikasi r7 tidak mengubah bytes atau hasil historis r5.

## Penghambat r7-on-Host berikutnya dan pengujian ulang r8

Uji fisik berikutnya menemukan `baseline_unavailable` ketika Host tetap menampilkan Ready tanpa Direct Project Peer yang dapat ditemukan, `DirectoryNotFoundException` akibat path panjang saat membuka Project terverifikasi yang sudah ada. Tinjauan Source juga menemukan risiko UUID bertingkat ketika direktori satu Project dipilih sebagai Projects root.

PR #209 digabungkan ke `main` pada 2026-10-08; perbaikannya **termasuk dalam ZIP r8 yang diterbitkan**. r8 lulus Windows Exact Release Validation (run 38019297086), tetapi pengujian ulang pada dua PC Windows fisik masih diperlukan: mencabut Ready saat Direct Seed hilang, membuka kembali Existing-Active melalui jalur pendek, dan menolak direktori Project UUID sebagai Projects root. Penyebab awal hilangnya Seed belum dipastikan. PASS campuran r6/r7 sebelumnya hanya berlaku pada cakupan awalnya; status tetap **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Cakupan saat ini

Presence, Selection, sinkronisasi Transform, lock/ownership dasar, operasi Same-Scene Hierarchy yang didukung, Project transfer P2P langsung, UX diagnosis/pemulihan, dan Windows path resilience telah diimplementasikan atau sedang distabilkan. r7 juga mencakup Windows firewall onboarding post-r5, fallback Seed port sibuk/tidak tersedia, Windows Project identity crash recovery, diagnostics tambahan, dan feedback SceneView `TeamForge · Locked by <owner>`.

Sinkronisasi Component/Inspector umum, Prefab/Asset umum, dan Internet NAT traversal/relay otomatis belum didukung. Persistensi Session M4 opsional sudah ada di kode sumber, tetapi belum diuji pada dua Editor fisik maupun paket rilis baru.

## Validasi fisik yang tersisa

1. Ekstrak **r11 persis** secara bersih di dua PC Windows dan uji Firewall onboarding/UAC, rule sempit Private + `LocalSubnet`, serta lifecycle-nya.
2. Paksa konflik/ketidaktersediaan Seed port pilihan; pastikan endpoint yang benar-benar diumumkan setelah fallback dapat dijangkau, lalu uji Host Stop/Start dan Fresh Guest transfer.
3. Simulasikan kehilangan process abnormal selama Project identity dan pastikan recovery aman serta tetap fail closed untuk identity ambigu/konflik.
4. Jalankan Fresh Host → Fresh Guest → Unity realtime smoke; pastikan feedback foreign-lock mudah dipahami dan hilang setelah release/takeover.
5. Pertahankan #182 sebagai pemantauan CI intermiten tanpa menutupinya dengan retry/skip; #79 tetap menjadi UX follow-up untuk gerakan SceneView sementara.

## Sumber acuan

Rincian kemampuan, blocker, dan bukti: [English STATUS](STATUS.md); pilihan versi/runtime/protokol yang tepat: [`release-contract.json`](../release-contract.json); identitas byte publikasi: [`builds/README.md`](../builds/README.md) dan SHA-256 GitHub Release.
