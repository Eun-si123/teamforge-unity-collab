# الحالة الحالية لـ TeamForge

**[v0.5.1-prealpha-wp5.1-r12](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r12) · 2026-12-26 UTC** — إصدار تجريبي لنظام Windows؛ لم يكتمل اختباره على جهازي Windows فعليين. **FIELD BLOCKED**. [Exact Release Validation](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51951473831)

**تحديث الشيفرة في 2026-12-27 UTC (غير مدرج في r12):** توسّع دعم نقل السكربتات بعد قبولها الصريح، وعروض حزم الأصول وإشعارات الحزم المثبتة، ومشاركة مقاطع الفيديو المؤهلة وSprite Atlas ونماذج .dae. يشمل المصدر أيضًا إعدادات محددة للمشروع (مشاهد البناء والإدخال والجودة والوقت ومسار التصيير والترتيب)، وتطبيق/إرجاع تجاوزات Prefab، والأصول الفرعية والقوائم الطويلة. نجح آخر تغييرين في الاختبارات الآلية على نسختي Unity 6.3 LTS والمحرر التجريبي. هذا لا يعني دعم جميع الأصول والأدوات أو التشغيل المباشر للفيديو أو التثبيت التلقائي للحزم أو ZIP جديدًا أو تحققًا على حاسوبين فعليين. **FIELD BLOCKED**. [#1632](https://github.com/Eun-si123/teamforge-unity-collab/pull/1632) [#1633](https://github.com/Eun-si123/teamforge-unity-collab/pull/1633) [#1634](https://github.com/Eun-si123/teamforge-unity-collab/pull/1634) [#1640](https://github.com/Eun-si123/teamforge-unity-collab/pull/1640) [#1641](https://github.com/Eun-si123/teamforge-unity-collab/pull/1641) · [#1640 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52071309096) · [#1641 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52076774718)

تحديث الشيفرة في 26-12-2026 UTC (غير مدرج في r12): يقلّل #1626 تعارضات المراجعات غير الضرورية عند تعديل مجموعات مستقلة من الكائنات الشقيقة في وقت واحد، وتبقى التعارضات الحقيقية بحاجة إلى تسوية. يضيف #1629 عروض مشاركة السكربتات مع معاينة الشيفرة وقبول صريح للإصدار المحدد؛ ويتطلب الإصدار الجديد قرارًا جديدًا. لا تشمل الميزة DLL أو الحزم أو الحذف أو النقل فقط. نجحت اختبارات التحرير الفوري والقفل الستة لكل PR على أشجار مطابقة لـ main، ونجح اختبار القبول واستعادة التعديلات بعد إعادة الترجمة في نسختي 6.3 LTS والمحرر التجريبي. لا يمثل ذلك حزمة ZIP جديدة أو تحققًا على حاسوبين فعليين. [#1626](https://github.com/Eun-si123/teamforge-unity-collab/pull/1626) · [#1629](https://github.com/Eun-si123/teamforge-unity-collab/pull/1629) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51976333750) · [STATUS](STATUS.md). **FIELD BLOCKED**.

> السجلات السابقة (r11 وما قبله) ↓

**2026-12-25 UTC:** تحديث الشفرة المصدرية (ليس إصدارًا جديدًا): يحتفظ #1615 بملف Scene المشتركة للمنضمين لاحقًا إذا حُذفت النسخة المحلية فقط وبقيت Scene في Hierarchy المشتركة. يحافظ #1569 على التعديلات المستلمة أثناء Play Mode الخاص للكائنات التي أُنشئت وحُفظت بعد الانضمام. ليس حزمة جديدة أو تحققًا على حاسوبيْن فعليين. الحدود والأدلة: [STATUS](STATUS.md). FIELD BLOCKED.

**حالة الشفرة بتاريخ 2026-12-25 UTC (ليست إصداراً جديداً):** دُمجت استعادة M5 وانتقال الإصدار وتسليم Guest ([#1563](https://github.com/Eun-si123/teamforge-unity-collab/pull/1563)، [#1566](https://github.com/Eun-si123/teamforge-unity-collab/pull/1566)) في main، ونجحت اختبارات CI المرتبطة على Unity وWindows. دُمجت أيضاً بعض عمليات Prefab الأصلية وإضافة Component وإزالته والتغييرات داخل النسخ. لم يُتحقق من توافق جميع المكونات والأصول أو الانتقال الكامل في Unity على حاسوبين فعليين. الفقرات الأقدم سجلات تاريخية؛ تبقى r11 دون تغيير والحالة **FIELD BLOCKED**. [الأدلة](STATUS.md).

تحديث 25-12-2026: دُمج #1598 و#1602 في main. تشارك الاتصالات التي تفاوضت على الميزة قيم Material والإعدادات المدعومة وScene Environment وإنشاء أصول Unity YAML المدعومة والتغييرات المحفوظة في ملفات Prefab والرسوم المتحركة ذات الصلة. لا تزال رسالة ملف الأصل المرمّزة محدودة بـ 49,152 بايت؛ وتنتظر الملفات الأكبر أو غير المدعومة Project Baseline. نجحت الحالات السبع المحددة في كل مسار من مسارات CI الثلاثة للمحرر الفوري (21/21). لا يثبت ذلك دعم أي أصل أو إعادة ترجمة السكربت فعلياً أو ZIP جديد أو التحقق على حاسوبين فعليين. [#1598](https://github.com/Eun-si123/teamforge-unity-collab/pull/1598) · [#1602](https://github.com/Eun-si123/teamforge-unity-collab/pull/1602) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51773504411).

دُمج [#1607](https://github.com/Eun-si123/teamforge-unity-collab/pull/1607) في main. توسّع دعم مشاركة الوسائط المؤهلة ونقل الأصول وإعادة تسميتها وتحرير Hierarchy المعتاد وإعادة الاتصال بعد Play Mode أو التجميع. قد يفقد التحرير المتزامن لإعادة التسمية أو النقل أحد التغييرات. نجحت [اختبارات Unity على main](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51793479092) الثمانية. راجع القيود في [STATUS بالإنجليزية](STATUS.md)؛ ليس إصدارًا جديدًا أو تحققًا على حاسوبين فعليين.

دُمج بعد ذلك [#1608](https://github.com/Eun-si123/teamforge-unity-collab/pull/1608): مشاركة Scene جديدة محفوظة ومدعومة، ورسم Tilemap، وتبديل Scene وإعادة الاتصال. نجحت [اختبارات Unity للطلب](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51807214393) 8/8. حدود الحجم والإصلاح غير المدمج لحذف Scene محليًا موضحة في [STATUS الإنجليزي](STATUS.md). لا حزمة جديدة ولا تحقق على حاسوبين فعليين.

تحديث 2026-12-25 UTC: دُمج الطلبان التاليان، واجتازت اختبارات Unity على main المسارات الثمانية. توسّع دعم Tilemap وإعادة الاتصال بعد Play Mode وحفظ العناصر الباقية عند حذف مجموعة مشتركة ومشاركة أصول بيانات Unity المدعومة عند الحفظ. ليست حزمة جديدة أو تحققًا على حاسوبين فعليين. راجع [STATUS](STATUS.md). [#1609](https://github.com/Eun-si123/teamforge-unity-collab/pull/1609) · [#1610](https://github.com/Eun-si123/teamforge-unity-collab/pull/1610) · [Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51829849791)

**التحقق الميداني قبل الإصدار:** اجتازت حزمة r11 المنشورة بصيغة ZIP التحقق الآلي، لكن لا يمكن استخدامها إلا لاختبار وظائف M1–M4 الموجودة في r11 نفسه. لا تتضمن الحزمة إصلاحات الشفرة اللاحقة أو [مقارنة التعديلات في Test Lab](TEST_LAB.md#compare-selected-edits-between-editors) الأحدث. لإدراج المقارنة في جولة ميدانية واحدة، انتظر إصدارًا مرشحًا أحدث لـ Windows يتضمن الميزة واجتازت حزمة ZIP الخاصة به التحقق، واستخدم المرشح نفسه على الحاسوبين الفعليين. طابق بصمة SHA-256 لحزمة ZIP على الحاسوبين واتبع [قائمة التحقق الميداني](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate) للتحقق من التحرير المعتاد، والحفظ وإعادة الفتح، وإعادة الاتصال، وإعادة تشغيل Coordinator، والحفاظ على نسخة Active السابقة. لا تجمع نتائج الملاحظة من مرشحين مختلفين. تظل حالة الإصدار **FIELD BLOCKED**.

**2026-12-12 UTC:** تحديث في الشفرة المصدرية (غير موجود في r11). يضيف [#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) إنشاء Capsule وCylinder بأدوات Unity الأصلية ودعم نوع Collider الخاص بهما. تحققت الاختبارات الآلية على ثلاثة إصدارات Unity من الإنشاء واستخدام CapsuleCollider الأصلي والحذف المشترك عبر TeamForge. لم يُتحقق من دورة التعديل والحفظ وإعادة الفتح لكل شكل، أو جميع طرق الحذف الأصلية، أو مشاريع URP/HDRP فعلية، أو جهازين فعليين. لا يزال M5 جزئياً: يعرض [#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) الأصول التي ربما نُقلت في معاينة Host، ويعرض [#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) لـ Guest عدد التغييرات المحلية المحفوظة عند نجاح المقارنة. إذا كشف الفحص قبل التفعيل ملفات تغيّرت، يُحفظ المشروع السابق وتُطلب مراجعة جديدة. لا يوجد دمج تلقائي، ولا تبديل Baseline في جلسة M4 الدائمة أثناء تشغيلها، ولا مشاركة مباشرة لوضع Prefab عام. آخر ZIP منشور هو r11، والحالة **FIELD BLOCKED**. لا تتلقى الإضافات القديمة التي لا تدعم هذا النوع حالة غير متوافقة.

[#1218](https://github.com/Eun-si123/teamforge-unity-collab/pull/1218) · [#1219](https://github.com/Eun-si123/teamforge-unity-collab/pull/1219): على main فقط (ليس في r11)، تتحقق اختبارات Unity لثلاثة إصدارات من احتفاظ نسخ الأشكال الأربعة الأصلية بحالة التعطيل وإعدادات Tag وLayer المدمجة المدعومة وإعدادات Static، مع بقاء Collider. لا يشمل ذلك إعدادات المشروع المخصّصة أو اختباراً على حاسوبين فعليين. اختبار النسخة ذات الإعدادات مع الخادم استخدم Cube تحديداً؛ وفُحصت شروط القبول للأشكال الأربعة.

**تحديث لاحق لحالة الشفرة المصدرية في 2026-12-11 (ليس إصدارًا):** لا تزال [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) مفتوحة. تغطي الشفرة الحالية وأدلة الاختبار مسارات العمل التالية، كلًّا على حدة:

| الإجراء المعتاد في Unity | النطاق الحالي | حدود التحقق |
| --- | --- | --- |
| تعديل مثيل Prefab موجود ومحفوظ | يمكن مشاركة تغيير الاسم ومربع التفعيل وإعدادات Tag وLayer وStatic، وتسجيلها كتجاوزات للخصائص. لا يمكن تغيير الأصل أو الترتيب أو الحذف دون فك الارتباط إلا للجذر الخارجي. لا يشمل ذلك إنشاء مثيلات جديدة بالطريقة المعتادة في Unity، أو التحرير في Prefab Mode، أو استعادة تعديلات المثيل الجارية عند تعطل المحرر. | تغطي اختبارات EditMode في [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) على ثلاثة إصدارات من Unity تغيير الاسم وتسجيل التجاوز، ورفض تغيير موضع عنصر داخلي، وتطبيق الحذف عند اللحاق بالحالة سواء ورد الابن أولًا أم الجذر. |
| حذف جذر Prefab مشترك ومحفوظ بعدما أضاف Guest ابنًا محليًا | يرفض TeamForge الحذف قبل إزالة GameObjects الأبناء المضافة محليًا، سواء عند التطبيق الفوري أم عند اللحاق بالحالة. لا يعيد ذلك محاولة العملية المحظورة تلقائيًا، ولا يحمي كل تعديل غير منشور على المكوّنات أو الخصائص. | تغطي اختبارات EditMode في [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) على ثلاثة إصدارات من Unity كلا المسارين دون Primitive Template Sync، وإعادة المحاولة بعد إزالة الإضافة المحلية. |
| مشاركة Hierarchy كبيرة أو لقطة حركات لمشارك ينضم لاحقًا | يمكن للمحررات التي تفاوضت على دعم التجزئة إرسال بيانات تهيئة Hierarchy وتلقي لقطات Hierarchy أو Transform تتجاوز حجم رسالة واحدة، ضمن حدود مستقلة لعدد السجلات والبايتات. يظل التوافق وشروط الانضمام إلى مزامنة Collider منفصلين؛ ولا يضمن ذلك انضمام كل Scene كبيرة. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166)، [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): اختبارات لمعالجة الرسائل في Unity وللانضمام المتأخر على الخادم، دون اختبار متكامل لمشهد كبير باستخدام محرري Unity على جهازين فعليين. |

هذه نتائج من الشفرة في الفرع الرئيسي والاختبارات الآلية، وليست حزمة r11 محدثة ولا تحققًا ميدانيًا جديدًا على حاسوبين. تسجل اللقطة الأقدم أدناه السعة السابقة، لا الحد الحالي لـHierarchy عند الإرسال المجزأ.

> تحديث الشفرة بتاريخ 11-12-2026 (ليس إصداراً جديداً): يشارك #1153 مربع تفعيل GameObject بين المحرّرات ويحتفظ به عند الاستعادة الدائمة، ويرفض #1155 محرّر Hierarchy أقدم لا يستطيع تمثيل كائن غير مفعّل. ومع #1154 و#1157 يمكن لـ Scene محفوظ حقيقي يضم حتى 512 من Box/SphereCollider الانضمام إلى التعاون على Collider؛ وكان يُرفض سابقاً نحو 250 Collider أو نحو 1,200 كائن معروض. ويسمح #1156 لـ Session واحدة بمشاركة نقل نحو 1,500 كائن مختلف بدلاً من 512، ويرفع حد نقطة الحفظ الدائمة إلى 8 MiB. ولا يزال Scene يضم أكثر من 2,048 GameObject غير قادر على الانضمام إلى التعاون على Collider، لأن مزامنة Hierarchy تحتمل 2,048 كحد أقصى في كل Session. الدليل هو اختبارات Node وUnity CI بمحرّر واحد وأقران Node فقط. يتقدم هذا التحديث على النص الأقدم أدناه. الحالة ما زالت FIELD BLOCKED. [STATUS.md](STATUS.md)

> تحديث الشفرة بتاريخ 10-12-2026 (ليس إصداراً جديداً): أُغلق مرشحا دمج M1–M5 ‏#620 و#817 دون دمج (5-12 و8-12-2026)، لذا لا يحتوي main على انتقال M4→M5 قيد التشغيل، وما زال المنسّق الذي يشغّل جلسة M4 دائمة يرفض تغيير Baseline أثناء تشغيلها. منذ دمج #1124 ‏(10-12-2026)، يفعّل مسار Host الحزمي في Unity على main ميزات M1–M4 افتراضياً، وعند نشر Baseline متغير ينقل مخزن الجلسة السابق إلى أرشيف دون حذف أي شيء؛ لا يتضمن r11 هذا التغيير، ولا يوجد بعد دليل عليه من محرّرَي Unity أو من أجهزة فعلية. لا حزمة جديدة منذ r11 ‏(21-11-2026)، ولا اختبار على جهازي Windows فعليين منذ r10 ‏(4-11-2026). يوسّع #1144 هذا المسار المفعّل افتراضياً: يمكن لإنشاء Cube/Sphere المشتركة استخدام الخامة الافتراضية لمسار التصيير؛ اختُبر ذلك بمسار تصيير برمجي مبسّط، لا في مشروع URP أو HDRP فعلي، وتُشارَك Cube/Sphere المنشأة تحت أب مشترك مع طبقة الأب، وتُقبل قيم Collider حتى ±100,000، وينضم المحرّر تلقائياً إلى التعاون على Collider عند الاتصال مع Scene محفوظ. تبقى النسخة المنشأة بأدوات Unity محلية إذا اختلفت مادتها أو إعداد Collider فيها عن الإعداد الافتراضي المدعوم، ولا تُرسل ككائن فارغ إلى المحرّرات الأخرى. لم تشمل هذه المرحلة الأشكال الأولية الأخرى أو وضع نُسخ من Prefab بأدوات Unity الأصلية أو تحرير عدة Scene. الدليل هو Unity CI بمحرّر واحد وأقران Node فقط. يتقدم هذا التحديث على النص الأقدم أدناه. الحالة ما زالت FIELD BLOCKED. [STATUS.md](STATUS.md)

> تحديث الشفرة بتاريخ 26-11-2026 (ليس إصداراً جديداً): دُمج إصلاح إعادة الحصول على قفل Transform رقم #643 وتعزيز التحقق من الأدلة المادية #617 و#618 في main. يتضمن r11 وظائف M1–M4 بما فيها استعادة SQLite الاختيارية، واجتاز التحقق الآلي من ملف ZIP المحدد؛ ولم يتغير r10. لم تُجر بعد اختبارات الوظائف الجديدة على محرري Windows فعليين، والتحقق من هوية ZIP المثبت واختبارات الحمل الطويلة. M5 منفذ جزئياً: معاينة تغييرات Host المحفوظة #586 ومراجعة تحديث Guest الموقّع #578. يبقى التكامل #620 مسودة غير مدمجة؛ والانتقال M4→M5 أثناء التشغيل ومزامنة Prefab عشوائية مباشرة غير مكتملين. لهذا التحديث الأولوية على الترجمة التاريخية أدناه. الحالة: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **تحديث الشيفرة المصدرية في 22-11-2026 (ليس إصدارًا جديدًا):** دُمجت طلبات السحب #578 و#611 و#610 و#613 و#608 في الفرع main. دُمج #612 أيضًا، فيما#607 الخاص بالتحرير الأصلي داخل Unity مسودة. لم يكتمل بعد تزامن Prefab الخارجية لحظيًا ولا الاختبار على جهازي Windows فعليين. لم يتغير ملف ZIP المنشور للإصدار r11، ولا تزال حالة الجاهزية **FIELD BLOCKED**. راجع [الحالة الحالية بالإنجليزية](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [كيف يعمل](HOW_IT_WORKS.ar.md)

_تمت مقارنة ترجمة المعاينة هذه مع الوثيقة الإنجليزية المرجعية `STATUS.md` بتاريخ 2026-11-20. للتفاصيل الدقيقة حول الأدلة وIssues والقرارات الحالية، تظل النسخة الإنجليزية هي المرجع._

**تحديث المصدر 2026-11-20:** اكتمل دمج M4 الاختياري لاستعادة Session عبر SQLite في PR #572. نتائج اختبارات r9/r10 على جهازَي Windows فعليين للتعاون الأساسي وإعادة الاتصال محفوظة كنجاح مُبلّغ عنه؛ لم تختبر تلك النتائج ميزة M4 الجديدة. حزمة r10 المنشورة لم تتغير والحالة **FIELD BLOCKED**.


> **معاينة عامة مبكرة: لا تستخدم TeamForge كنسخة وحيدة أو كوسيلة الاسترداد الوحيدة لأي Unity Project مهم.** احتفظ بنسخ احتياطية، ويفضل الاختبار على Projects يمكن الاستغناء عنها.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## الملخص الحالي

- خط المنتج: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- أحدث مرشح منشور: `v0.5.1-prealpha-wp5.1-r12`
- Source commit لـ r12: `a35100dda4658c1cda5e661834a64db4d7413629`
- Windows ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r12-win-x64.zip`
- SHA-256: `29e31f1400686a4007df0e70999cbb4e221be6ebaab5388e4df370ed35421063`
- الهدف: Windows x64
- جاهزية الإصدار: **FIELD BLOCKED**
- خط Unity: `6000.3` (Editor الاختبار المسجل: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## تكامل M1 في الشيفرة المصدرية: تحرير Collider المشترك

يتطلب M1 تفعيلًا صريحًا من المصدر، ولا يتضمنه ملف ZIP المنشور r10. يشارك قيم trigger وcenter وsize/radius في BoxCollider/SphereCollider ضمن Scene محفوظة غير مرتبطة بـ Prefab، عبر المسار الفعلي: التحقق من بايتات Scene/meta الموقعة → Server Authority → WebSocket → Unity Editor. بعد القبول الأولي، تستخدم التعديلات المتواصلة دون حفظ سجل runtime ledger في الخادم وrevision/history المشتركة وقفل GameObject. توفر نافذة Collider Collaboration تراجعًا وإعادة Undo/Redo مشروطين لتغييرات المستخدم نفسه، وصندوق استرداد لمراجعة القيم المحلية غير المؤكدة وإعادة إرسالها صراحة. تثبيت الخادم وتقرير التطبيق في Editor والحفظ على القرص حالات منفصلة.

تُقسم الأدلة إلى أربع مراحل. **التنفيذ**: دُمج M1 في main عبر [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **التحقق الآلي**: نجحت اختبارات Node WebSocket الفعلية. **تكامل Unity**: نجح [CI للمصدر المحدد](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) في اختبارات تعديل Collider وUndo المشروط وإعادة الاتصال باستخدام Editor فعلي واحد وpeer Node على ثلاثة إصدارات من Unity؛ تشغيل Unity محليًا على Linux ما زال NOT RUN. **الحزمة وأجهزة Windows الفعلية**: اختبار Editor على جهازين فعليين وحزمة جديدة ما زال **NOT RUN**. حزمة ZIP r10 المنشورة لم تتغير، والحالة **FIELD BLOCKED**. إضافة/إزالة M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) وتصحيح الانضمام المتأخر [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) دُمجا في main بتاريخ 2026-11-18 كميزة في المصدر تتطلب التفعيل وتكون معطلة افتراضيًا. نجح CI باستخدام Editor فعلي واحد وpeer Node على ثلاثة إصدارات Unity، لكن اختبار جهازين فعليين والحزمة الجديدة ما زال **NOT RUN**. إصدار r10 المنشور لا يتضمن M1/M2. في 2026-11-19 دُمجت ميزة M3 لإنشاء وحذف Cube/Sphere المدمجين والمشتركين في main عبر PR #569 كميزة مصدر تحتاج تفعيلًا صريحًا. نجح CI باستخدام Editor فعلي واحد وNode peer في ثلاثة إصدارات Unity (40 فحص PR). اختبار جهازي Editor فعليين والحزمة الجديدة ما زال NOT RUN؛ إصدار r10 المنشور لا يتضمن M3 والحالة FIELD BLOCKED.

الحدود: Scene واحدة لكل Session، و128 Session محتفظًا بها في الذاكرة، و512 Collider/1536 خاصية، وقيم منتهية ضمن ±100/0–100. تبقى الحقول غير المدعومة محلية. إضافة وحذف Component وPrefab وحذف مالك Collider المقبول أو أسلافه تتطلب M2 وتُرفض في مسار M1 النشط. يجب على المحررين التفاوض على الإمكانية المتوافقة والانضمام إليها. يبقى ledger في الذاكرة بعد انقطاع جميع peers، لكن في وضع M1 القديم دون تفعيل M4 **تُفقد الحالة عند إعادة تشغيل الخادم**. أُدمج الآن وضع M4 الاختياري الذي يحفظ حالة Session المؤكدة في SQLite. اختبار Unity Editor اثنين، وlate join لثلاثة مشاركين، والحفظ وإعادة الفتح، وثمانية Editors لساعة، وحزمة Windows المطابقة تظل عمليات تحقق منفصلة لم تُنجز. أُدمجت ميزات M2/M3/M4 في المصدر؛ يلزم تحقق ميداني منفصل للميزات الجديدة. راجع [STATUS الإنجليزي](STATUS.md) و[إعداد التشغيل](../server/README.md).

## تحديث إصدار r8 وحدود الأدلة

نُشر r8 في 2026-10-10، ويتضمن إصلاحات PR #209 المتعلقة بصحة Direct Seed ومسار Existing-Active ومنع جذر المشروع المتداخل. نجح اختبار Windows Exact Release Validation للحزمة المنشورة (التشغيل 38019297086)، لكن **لم يُختبر r8 بعد على جهازَي Windows فعليين**؛ الحالة **FIELD BLOCKED**. تفاصيل r7 التالية سجل تاريخي، ولا تثبت نجاح إصلاحات r8. تغييرات PR #217 وPR #219 اللاحقة غير موجودة في حزمة r8.

## حدود دليل r7

تم نشر r7 في 2026-10-03 من commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a، ثم نجح في **Exact Release Validation** على Windows. أعادت الأتمتة تنزيل ZIP من Release، وتحققت من SHA-256 ومن كل hash في release manifest، وفكّت الحزمة من working directory مختلف إلى مسار جديد يحوي أحرفًا كورية ومسافات، ثم تحققت من Runtime/Node المضمّن، وسلوك Launcher بنمط fail-closed، وWindows path resilience، واختبارات junction حقيقية.

هذا **دليل آلي للحزمة المنشورة نفسها**. وفي اختبار فعلي لاحق باستخدام Host من r6 وGuest دقيق من r7، أعاد Guest استخدام managed root السابق بدون خطأ `destination_contains_unmanaged_content`، وبعد تغيير profile شبكة Host الموثوقة من Public إلى Private تقدّم التدفق عبر Publisher trust ثم Project receive ثم فتح Unity واتصال TeamForge كما أفاد المستخدم. ما زال ذلك لا يثبت exact r7 على الجهازين معًا، أو Fresh UAC بدون صلاحيات مرتفعة، أو Seed-port fallback، أو recovery بعد فقدان process فعليًا. لذلك تبقى الحالة FIELD BLOCKED.

يبقى دليل r5 الفعلي بتاريخ 2026-08-31 صالحًا للسيناريوهات التي نُفذت فعلًا: reconnect وlate join وreceive/resume وlong path وlock contention وSeed `5091`/transfer. نشر r7 لا يغير bytes أو النتائج التاريخية لـ r5.

## عوائق r7-on-Host اللاحقة وإعادة اختبار r8

كشفت الاختبارات الفعلية اللاحقة خطأ `baseline_unavailable` رغم استمرار Host في عرض Ready دون Direct Project Peer يمكن اكتشافه، وخطأ المسار الطويل `DirectoryNotFoundException` عند فتح Project موثّق موجود. وكشفت مراجعة Source أيضًا خطر تداخل UUID عند اختيار مجلد Project منفرد بوصفه Projects root.

دُمج PR #209 في `main` بتاريخ 2026-10-08، وإصلاحاته **مضمّنة في ZIP r8 المنشور**. نجح r8 في Windows Exact Release Validation (التشغيل 38019297086)، لكن إعادة الاختبار على جهازَي Windows فعليين ما زالت مطلوبة: إلغاء Ready عند فقدان Direct Seed، وإعادة فتح Existing-Active عبر المسار القصير، ورفض مجلد Project UUID بوصفه Projects root. سبب فقدان Seed الأصلي غير مؤكد. نجاح r6/r7 المختلط يبقى صالحًا لنطاقه السابق فقط؛ الحالة **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## النطاق الحالي

تم تنفيذ Presence وSelection ومزامنة Transform وlock/ownership الأساسي وعمليات Same-Scene Hierarchy المدعومة وP2P Project transfer المباشر وUX التشخيص/الاسترداد وWindows path resilience، أو أنها في مرحلة التثبيت. يتضمن r7 أيضًا Windows firewall onboarding بعد r5، وfallback عند انشغال/عدم توفر Seed port، وWindows Project identity crash recovery، وdiagnostics إضافية، وإشارة SceneView `TeamForge · Locked by <owner>`.

لا تزال مزامنة Component/Inspector العامة وPrefab/Asset collaboration العامة وInternet NAT traversal/relay التلقائي غير مدعومة. تم دمج M4 الاختياري لاستعادة Session في المصدر، لكن اختبار الجهازين والحزمة الجديدة لم يكتمل.

## التحقق الميداني المتبقي

1. تحقق من SHA-256 على الجهازين ثم اتبع قائمة الاختبارات باستخدام ملف ZIP نفسه للإصدار r12. [Test Lab](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)

### السجلات السابقة (r11 وما قبله)

عند استخدام r11، تقتصر هذه القائمة على التحقق الخاص بذلك الإصدار.

1. فك **r11 نفسه** حديثًا على جهازي Windows واختبار Firewall onboarding/UAC، والقواعد الضيقة Private + `LocalSubnet` وlifecycle الخاص بها.
2. فرض تعارض/عدم توفر Seed port المفضل، والتأكد من إمكانية الوصول فعليًا إلى endpoint المعلن بعد fallback، مع Host Stop/Start وFresh Guest transfer.
3. محاكاة فقدان process غير طبيعي أثناء Project identity والتأكد من recovery آمن مع استمرار fail closed للهويات الغامضة/المتعارضة.
4. تنفيذ Fresh Host → Fresh Guest → Unity realtime smoke، والتأكد من وضوح foreign-lock feedback واختفائه بعد release/takeover.
5. إبقاء #182 للمراقبة المتقطعة في CI دون إخفائه بواسطة retry/skip؛ ويبقى #79 متابعة UX للحركة المؤقتة في SceneView.

## المصادر المرجعية

لتفاصيل القدرات وblockers والأدلة راجع [English STATUS](STATUS.md)؛ وللاختيارات الدقيقة [`release-contract.json`](../release-contract.json)؛ ولهوية bytes المنشورة [`builds/README.md`](../builds/README.md) وSHA-256 في GitHub Release.
