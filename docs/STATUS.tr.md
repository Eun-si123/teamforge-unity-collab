# TeamForge güncel durumu

**2026-12-12 UTC:** Kaynak güncellemesi (r11'e dahil değil). [#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) Unity'nin yerleşik Capsule ve Cylinder oluşturma işlemlerini ve ilgili Collider türünü destekler. Üç Unity sürümündeki otomatik testler oluşturmayı, özgün CapsuleCollider'ın kullanılmasını ve TeamForge'un paylaşımlı silme işlemini doğruladı. Her şekli düzenleyip kaydetme ve yeniden açmanın tamamı, tüm yerleşik silme yolları, gerçek URP/HDRP projeleri ve iki fiziksel bilgisayar doğrulanmadı. M5 kısmi: [#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) Host önizlemesinde olası varlık taşımalarını gösterir; [#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) karşılaştırma yapılabildiğinde Guest'e kaydedilmiş yerel değişikliklerin sayısını gösterir. Etkinleştirmeden önce değişen dosyalar tespit edilirse mevcut proje korunur ve yeniden inceleme gerekir. Otomatik birleştirme, çalışan kalıcı M4 oturumunda temel sürümün yerinde değişimi ve genel Prefab yerleşiminin canlı paylaşımı yoktur. Son yayımlanan ZIP r11; durum **FIELD BLOCKED**. Türü desteklemeyen eski eklentilere uyumsuz durum gönderilmez.

[#1218](https://github.com/Eun-si123/teamforge-unity-collab/pull/1218) · [#1219](https://github.com/Eun-si123/teamforge-unity-collab/pull/1219): Yalnızca main kaynak kodunda (r11’de değil): üç Unity sürümündeki testler dört yerleşik şeklin kopyalarında devre dışı durumun, desteklenen yerleşik Tag ve Layer ayarlarının, Static ayarlarının ve Collider’ın korunduğunu doğruluyor. Projeye özgü ayarlar ve iki fiziksel bilgisayar kapsam dışı. Sunucuyla uçtan uca testte ayarları değiştirilmiş bir Cube kopyası kullanıldı; katılım kontrolleri dört şekli de kapsadı.

**2026-12-11 tarihli sonraki kaynak kodu kontrol noktası (sürüm değildir):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) açık kalmaya devam ediyor. Güncel kaynak kodu ve test kanıtları şu ayrı iş akışlarını kapsıyor:

| Unity'deki olağan işlem | Mevcut kapsam | Doğrulama sınırı |
| --- | --- | --- |
| Var olan kayıtlı bir Prefab örneğini düzenlemek | Ad, etkinlik onay kutusu ve Tag/Layer/Static ayarları paylaşılabilir ve özellik geçersiz kılmaları olarak kaydedilebilir. Prefab bağı açılmadan yalnızca en dış kökün üst nesnesi veya sırası değiştirilebilir ya da kök silinebilir. Unity'nin olağan araçlarıyla yeni örnek oluşturma, Prefab Mode'da düzenleme ve Editör çöktüğünde tamamlanmamış örnek düzenlemelerini kurtarma kapsam dışıdır. | [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) kapsamındaki üç Unity sürümünde EditMode testleri; ad değişikliğini ve geçersiz kılmayı, içteki bir nesnenin yerleşim değişikliğinin reddini ve eksik silme işleminin önce alt nesne ya da önce kök sırasıyla uygulanmasını kapsar. |
| Guest yerel bir alt nesne eklemişken paylaşılan kayıtlı Prefab kökünü silmek | TeamForge, yerel olarak eklenen alt GameObjects silinmeden önce işlemi reddeder; bu hem anında uygulamada hem de eksik değişiklikler alınırken geçerlidir. Engellenen işlem otomatik olarak yeniden denenmez ve yayımlanmamış her bileşen veya özellik değişikliği korunmaz. | [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) kapsamındaki üç Unity sürümünde EditMode testleri, Primitive Template Sync olmadan iki yolu da ve yerel ekleme kaldırıldıktan sonra yeniden denemeyi kapsar. |
| Büyük bir Hierarchy'yi veya sonradan katılanlar için hareket anlık görüntüsünü paylaşmak | Parçalı iletişim desteği üzerinde anlaşan Editörler, Hierarchy başlangıç verilerini gönderebilir ve tek bir iletiye sığmayan Hierarchy veya Transform anlık görüntülerini ayrı kayıt sayısı ve bayt sınırları içinde alabilir. Uyumluluk ve Collider eşitlemesine kabul ayrı koşullara bağlıdır; her büyük Scene'in katılabileceği garanti edilmez. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): Unity'de ileti işleme ve sunucuda sonradan katılma kontrolleri; büyük bir Scene için iki fiziksel bilgisayarda iki Unity Editörüyle tam test yoktur. |

Bunlar ana dalın kaynak kodu ve otomatik test sonuçlarıdır; güncellenmiş bir r11 paketi veya iki bilgisayarda yeni saha doğrulaması değildir. Aşağıdaki önceki anlık kayıt, güncel parçalı Hierarchy sınırını değil, eski kapasiteyi gösterir.

> 11.12.2026 kaynak kodu güncellemesi (yeni sürüm değil): #1153 bir GameObject’in etkin onay kutusunu Editor’ler arasında paylaşır ve kalıcı kurtarmada korur; #1155 etkin olmayan bir nesneyi temsil edemeyen eski bir Hierarchy Editor’ünü reddeder. #1154 ve #1157 ile 512’ye kadar Box/SphereCollider içeren gerçek, kaydedilmiş bir Scene Collider iş birliğine katılabilir; önceden yaklaşık 250 Collider veya yaklaşık 1.200 çizilen nesne zaten reddediliyordu. #1156 bir Session’ın 512 yerine yaklaşık 1.500 farklı nesnenin taşınmasını paylaşmasına izin verir ve kalıcı denetim noktasını 8 MiB’ye yükseltir. 2.048’den fazla GameObject içeren bir Scene hâlâ Collider iş birliğine katılamaz, çünkü Hierarchy eşitlemesi bir Session’da en fazla 2.048 tane tutar. Kanıt: yalnızca Node testleri ve tek Editor ile Node eşleriyle Unity CI. Bu güncelleme aşağıdaki eski metnin önüne geçer. Durum hâlâ FIELD BLOCKED. [STATUS.md](STATUS.md)

> 10.12.2026 kaynak kodu güncellemesi (yeni sürüm değil): M1–M5 entegrasyon adayları #620 ve #817 birleştirilmeden kapatıldı (05.12 ve 08.12.2026); bu nedenle main’de çalışan bir M4→M5 geçişi yok ve çalışan bir kalıcı M4 Session’a sahip Coordinator, oturum sürerken Baseline değişikliğini hâlâ reddediyor. #1124 (10.12.2026’da birleştirildi) ile main’deki paketli Unity Host akışı M1–M4’ü varsayılan olarak açıyor ve değişen bir Baseline yayımlarken önceki Session deposunu hiçbir şey silmeden arşive taşıyor; r11 bu değişikliği içermiyor ve bunun için henüz iki Unity Editor veya fiziksel PC kanıtı yok. r11’den (21.11.2026) bu yana yeni paket, r10’dan (04.11.2026) bu yana da iki fiziksel Windows PC testi yok. #1144 varsayılan olarak açık bu akışı genişletiyor: paylaşılan Cube/Sphere oluşturma, işlem hattının varsayılan materyalini kullanabiliyor; testler gerçek bir URP veya HDRP projesinde değil, asgari bir Scriptable Render Pipeline ile yapıldı, paylaşılan bir üst nesnenin altında oluşturulan Cube/Sphere üst nesnenin katmanıyla paylaşılıyor, ±100.000’e kadar Collider değerleri kabul ediliyor ve kaydedilmiş bir Scene ile bağlanan Editor, Collider iş birliğine otomatik olarak katılıyor. Unity’de çoğaltılan bir nesnenin malzemesi ya da Collider’ı desteklenen varsayılandan farklıysa nesne yerelde kalıyor; diğer Editor’lere boş nesne gönderilmiyor. Bu aşamada diğer temel şekiller, Unity’nin yerleşik araçlarıyla Prefab örneği yerleştirme ve birden çok Scene düzenleme desteklenmiyordu. Kanıt: yalnızca tek Editor ve Node eşleriyle Unity CI. Bu güncelleme aşağıdaki eski metnin önüne geçer. Durum hâlâ FIELD BLOCKED. [STATUS.md](STATUS.md)

> 26.11.2026 kaynak kodu güncellemesi (yeni sürüm değil): Transform kilidini yeniden alma düzeltmesi #643 ve fiziksel kanıt doğrulamasını güçlendiren #617, #618 main dalına birleştirildi. r11, isteğe bağlı SQLite kurtarması dahil M1–M4’ü içerir ve tam ZIP otomatik doğrulamasını geçti; r10 değişmedi. Yeni özelliklerin iki fiziksel Windows Editor, kurulu ZIP kimliği ve uzun süreli yük testleri henüz yapılmadı. M5 kısmen tamamlandı: Host kayıtlı değişiklik önizlemesi #586 ve imzalı Guest güncelleme incelemesi #578. #620 entegrasyonu birleştirilmemiş taslaktır; çalışma sırasında M4→M5 geçişi ve rastgele Prefab canlı eşitlemesi tamamlanmadı. Bu güncelleme aşağıdaki tarihsel çeviriden önceliklidir. Durum: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **22.11.2026 kaynak kodu güncellemesi (yeni sürüm değildir):** #578, #611, #610, #613 ve #608 numaralı PR'ler main dalına birleştirildi. #612 de birleştirildi; Unity'nin yerel düzenleme akışına yönelik #607 ise taslak durumunda. Haricî Prefab'ların gerçek zamanlı eşitlenmesi ve iki fiziksel Windows bilgisayarla testler henüz tamamlanmadı. Yayımlanmış r11 ZIP değişmedi; durum **FIELD BLOCKED** olarak sürüyor. Ayrıntılar için [güncel İngilizce durum](STATUS.md) sayfasına bakın.

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Nasıl çalışır](HOW_IT_WORKS.tr.md)

_Bu önizleme çevirisi, 2026-11-20 tarihli kanonik İngilizce `STATUS.md` ile karşılaştırılmıştır. Ayrıntılı kanıtlar, Issues ve güncel kararlar için İngilizce sürüm esas alınır._

**Kaynak güncellemesi 2026-11-20:** M4 (#572) isteğe bağlı SQLite Session kurtarmasını kaynak koda ekledi. Temel işbirliği ve yeniden bağlanma için iki gerçek Windows PC ile r9/r10 testleri zaten yapıldı ve PASS bildirildi; bu testler M4 kapsamını içermiyordu. Yayımlanan r10 paketi değişmedi ve durum **FIELD BLOCKED**.


> **Erken genel önizleme: TeamForge'u önemli bir Unity Project için tek kopya veya tek kurtarma yöntemi olarak kullanmayın.** Yedek tutun ve mümkünse silinebilir test Projectleri kullanın.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Güncel özet

- Ürün hattı: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- En yeni yayımlanmış aday: `v0.5.1-prealpha-wp5.1-r11`
- r11 Source commit: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- Windows ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Hedef: Windows x64
- Release hazırlığı: **FIELD BLOCKED**
- Unity hattı: `6000.3` (kayıtlı test Editor: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Kaynak kodda M1 entegrasyonu: ortak Collider düzenleme

M1 kaynak kodda açıkça etkinleştirilir; yayımlanmış r10 ZIP içinde değildir. Kaydedilmiş, Prefab olmayan Scene içindeki BoxCollider/SphereCollider trigger, center ve size/radius değerlerini gerçek hat üzerinden paylaşır: imzalı Scene/meta baytlarının doğrulanması → Server Authority → WebSocket → Unity Editor. İlk kabulden sonra kaydetmeden yapılan sürekli düzenlemeler sunucu ledger'ını, ortak revision/history ve GameObject kilidini kullanır. Collider Collaboration penceresi kendi değişiklikleri için koşullu Undo/Redo ve onaylanmamış yerel değerleri inceleyip açıkça yeniden göndermek için kurtarma kutusu sunar. Sunucu commit'i, Editor uygulama raporu ve diske kayıt ayrı durumlardır.

Kanıt dört aşamadır. **Uygulama**: M1, [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533) ile main dalına birleştirildi. **Otomatik doğrulama**: gerçek Node WebSocket testleri başarılı. **Unity entegrasyonu**: [Kesin kaynak CI testi](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) üç Unity sürümünde gerçek bir Editor ve Node peer ile Collider düzenleme, koşullu Undo ve yeniden bağlanma testlerini geçti; Linux üzerinde yerel Unity çalıştırması NOT RUN. **Paket ve fiziksel Windows**: iki fiziksel Editor ve yeni paket testleri **NOT RUN**. Yayınlanan r10 ZIP değişmedi, durum **FIELD BLOCKED**. M2 ekleme/silme [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) ve geç katılım düzeltmesi [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565), 2026-11-18 tarihinde main dalına birleştirildi. Varsayılan olarak kapalı kaynak özelliğidir. Üç Unity sürümünde gerçek bir Editor ve Node peer CI testi geçti; iki fiziksel Editor ve yeni paket **NOT RUN**. Yayınlanan r10, M1/M2 içermez. 2026-11-19 tarihinde yerleşik Cube/Sphere ortak oluşturma/silme M3, PR #569 ile main dalına isteğe bağlı kaynak özelliği olarak birleştirildi. Gerçek Editor ve Node peer CI üç Unity sürümünde geçti (40 PR kontrolü). İki fiziksel Editor ve yeni paket NOT RUN; yayımlanmış r10 M3 içermez, durum FIELD BLOCKED.

Sınırlar: Session başına bir Scene, bellekte tutulan 128 Session, 512 Collider/1536 özellik ve sonlu ±100/0–100 değerleri. Desteklenmeyen alanlar yerel kalır. Component ekleme/silme, Prefab ve kabul edilmiş Collider sahibini veya üst nesnelerini silme M2 gerektirir ve etkin M1 yolunda reddedilir. Düzenleyenler uyumlu yeteneği müzakere ederek katılmalıdır. Tüm peer'lar ayrıldıktan sonra ledger bellekte kalır, ancak **M4 etkin değilse sunucu yeniden başlatıldığında kaybolur**. Kaynak koduna eklenen isteğe bağlı M4 modu, onaylanmış Session durumunu SQLite üzerinde saklar. İki Unity Editor, üç kişilik late join, kaydetme/yeniden açma, sekiz Editor ile bir saat ve tam Windows paketi ayrı doğrulamalar olarak bekler. M2/M3/M4 kaynak koda birleştirildi; yeni özelliklerin fiziksel doğrulamaları ayrı kaldı. [İngilizce STATUS](STATUS.md) ve [çalıştırma ayarlarına](../server/README.md) bakın.

## r8 yayını ve kanıt sınırları

r8, 2026-10-10 tarihinde yayımlandı. Direct Seed durumunu doğrulayan, güvenilir Existing-Active açılışını sağlayan ve iç içe Project root seçimini reddeden PR #209 düzeltmelerini içerir. Yayımlanan ZIP, Windows Exact Release Validation testini (çalıştırma 38019297086) geçti; ancak **r8 henüz iki fiziksel Windows PC üzerinde test edilmedi**. Durum **FIELD BLOCKED** olarak kalıyor. Aşağıdaki r7 sonuçları tarihsel kayıtlardır ve r8 saha doğrulaması değildir. Daha sonra birleştirilen PR #217 ve #219, r8 ZIP içinde bulunmaz.

## r7 kanıt sınırı

r7, d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a commit'inden 2026-10-03 tarihinde yayımlandı ve ardından Windows **Exact Release Validation** testini geçti. Otomasyon Release ZIP'ini yeniden indirdi; SHA-256 ve release manifest içindeki tüm dosya hashlerini doğruladı; farklı bir çalışma dizininden Korece karakter ve boşluk içeren yeni bir yola çıkardı; paketli Runtime/Node, Launcher fail-closed davranışı, Windows path resilience ve gerçek junction testlerini doğruladı.

Bu, **tam olarak yayımlanan paket için otomatik kanıttır**. Daha sonraki fiziksel testte r6 Host ve exact r7 Guest kullanıldı; mevcut managed root `destination_contains_unmanaged_content` olmadan yeniden kullanıldı. Güvenilen Host LAN profili Public'ten Private'a değiştirildikten sonra akış Publisher trust, Project receive ve Unity açılışı üzerinden kullanıcının bildirdiği TeamForge bağlantısına kadar ilerledi. Bu hâlâ iki PC'de exact r7, yükseltilmemiş yeni UAC onboarding, Seed port fallback veya anormal process kaybı sonrası fiziksel Project identity recovery kanıtı değildir. Bu nedenle FIELD BLOCKED durumu sürer.

2026-08-31 tarihli r5 fiziksel kanıtı, o gün gerçekten çalıştırılan reconnect, late join, receive/resume, long path, lock contention ve Seed `5091`/transfer senaryoları için geçerliliğini korur. r7'nın yayımlanması r5 byte'larını veya geçmiş sonuçları değiştirmez.

## Sonraki r7-on-Host engelleri ve r8 ile yeniden test

Sonraki fiziksel testler, keşfedilebilir Direct Project Peer yokken Host Ready görünmesine rağmen `baseline_unavailable`, mevcut doğrulanmış Project açılırken uzun yol kaynaklı `DirectoryNotFoundException` sorunlarını ortaya çıkardı. Source incelemesi ayrıca tek bir Project dizini Projects root olarak seçildiğinde iç içe UUID oluşma riskini belirledi.

PR #209, 2026-10-08 tarihinde `main` dalına birleştirildi; düzeltmeler **yayımlanan r8 ZIP içinde bulunuyor**. r8, Windows Exact Release Validation testini (çalıştırma 38019297086) geçti; ancak iki fiziksel Windows PC üzerinde yeniden test gerekiyor: Direct Seed kaybolunca Ready durumunun kaldırılması, Existing-Active projesinin kısa yol üzerinden yeniden açılması ve Project UUID dizininin Projects root olarak reddedilmesi. Seed kaybının ilk nedeni henüz doğrulanmadı. Önceki karma r6/r7 PASS yalnızca ilk kapsamı için geçerli; durum **FIELD BLOCKED** olarak kalıyor.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Güncel kapsam

Presence, Selection, Transform eşitleme, temel lock/ownership, desteklenen Same-Scene Hierarchy işlemleri, doğrudan P2P Project transfer, tanılama/kurtarma UX'i ve Windows path resilience uygulanmış veya stabilizasyon aşamasındadır. r7 ayrıca post-r5 Windows firewall onboarding, meşgul/kullanılamayan Seed port fallback, Windows Project identity crash recovery, ek diagnostics ve SceneView `TeamForge · Locked by <owner>` geri bildirimini içerir.

Genel Component/Inspector eşitleme, Prefab/genel Asset collaboration ve otomatik Internet NAT traversal/relay henüz desteklenmiyor. İsteğe bağlı kalıcı M4 Session kurtarma kaynak koda eklendi; iki fiziksel Editor ve yeni paket testi henüz yapılmadı.

## Kalan fiziksel doğrulama

1. **Tam r11** paketini iki Windows PC'ye temiz biçimde çıkarıp Firewall onboarding/UAC, Private + `LocalSubnet` ile sınırlı kurallar ve lifecycle'ı doğrulayın.
2. Tercih edilen Seed port için çakışma/kullanılamama durumu oluşturun; fallback sonrası gerçekten ilan edilen endpoint'in erişilebilir olduğunu, Host Stop/Start ve Fresh Guest transfer'i doğrulayın.
3. Project identity sırasında anormal process kaybı simüle edip güvenli recovery'yi ve belirsiz/çakışan identity durumlarında fail closed davranışını doğrulayın.
4. Fresh Host → Fresh Guest → Unity realtime smoke çalıştırın; foreign-lock geri bildiriminin anlaşılır olduğunu ve release/takeover sonrasında kaybolduğunu kontrol edin.
5. #182 aralıklı CI izlemesi olarak kalsın ve retry/skip ile gizlenmesin; #79 geçici SceneView hareketi için UX follow-up olarak kalsın.

## Kaynaklar

Yetenekler, blockerlar ve kanıt ayrıntıları için [English STATUS](STATUS.md); kesin seçimler için [`release-contract.json`](../release-contract.json); yayımlanan byte kimliği için [`builds/README.md`](../builds/README.md) ve GitHub Release SHA-256 kullanın.
