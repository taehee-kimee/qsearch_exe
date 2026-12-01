using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace QuizHelper.Services
{
    /// <summary>
    /// OCR 후처리 보정 (ocr-postproc). 웹앱 js/ocr-postproc.js의 검증된 구현을 그대로 포팅한 공용 유틸.
    /// 일반판·AI판 공용 경로인 <see cref="CsvDataService.NormalizeText"/> / ExtractChoices 에서 호출된다.
    ///
    /// 보정 ⑴ ParseOptions: 보기 번호 마커("1. 2. 3. 4.")로 번호→텍스트 매핑을 복원한다.
    ///   OCR이 세로 칸을 "1.기름 3.설탕 2.소금 4.식초"처럼 번호·순서가 어긋나게 읽어도 번호 기준 재조립.
    ///   1~4가 모두 또렷이 있을 때만 적용(아니면 Options=null → 호출부가 기존 로직 유지, 회귀 방지).
    ///
    /// 보정 ⑵ HanjaToReading / MakeQKey: 한자를 "삭제" 대신 "한글 읽기"로 치환한다.
    ///   한자를 지우던 매칭 키가 "廣州의 독음은?"과 "乖愎의 독음은?"을 같은 키로 충돌시키던 것을,
    ///   읽기 사전(1583자)으로 치환해 분리한다. 사전에 없는 한자는 원형 유지.
    ///   NormalizeText가 OCR 텍스트와 족보(CSV) 질문 양쪽에 동일하게 호출되므로 양쪽 모두 적용된다.
    ///
    /// 사전 포함 방식: 코드에 임베드(패킹 문자열 상수 → 정적 Dictionary 1회 구성).
    ///   JSON 런타임 로드/파일 I/O/역직렬화 의존성이 없어 캡처마다 동기로 즉시 쓸 수 있고,
    ///   배포본 위치(설치 폴더·%APPDATA% 등)와 무관하게 항상 동작한다. 웹앱도 같은 이유로 인라인 임베드.
    /// </summary>
    internal static class OcrPostproc
    {
        // 한자(1글자) + 한글 읽기(1글자) 쌍을 이어붙인 패킹 문자열.
        // hanja_readings.json(1583자, 모든 읽기 1글자)에서 생성. 짝수 인덱스=한자, 홀수 인덱스=읽기.
        private const string PACKED =
            "一일丁정七칠丈장三삼上상下하不불丑축世세中중丹단主주乃내久구之지乎호乖괴乘승乙을九구乞걸也야乳유乾건亂난事사二이于우互호五오井정亞아亡망交교亥해亦역京경人인仁인今금介개仍잉他타付부仙선代대令영以이仲중企기伯백伴반似사伽가佃전位위低저住주佑우何하佛불作작佳가" +
            "使사侃간來내侍시供공依의俊준俗속保보信신修수俯부俱구倍배倒도候후借차倫윤倻야偃언假가偏편偕해做주健건偶우傀괴傍방傑걸備비傲오傳전債채傷상傾경像상僞위僧승價가儀의億억儉검儒유儡뇌優우元원兄형充충兆조先선光광克극兎토兒아兢긍入입內내全전八팔公공六육共공兵병其기" +
            "具구典전兼겸再재冠관冥명冬동凄처凉양凌능凍동凡범凱개凶흉凸철凹요出출刀도分분切절刊간刎문初초別별利이刮괄到도制제刹찰刻각則칙前전剛강剩잉副부割할剽표劇극劍검劒검力역功공加가助조劫겁勇용勉면勒늑動동務무勝승勞노勢세勵여勸권勿물化화北북匙시匠장匡광匣갑區구十십" +
            "千천午오半반卍만卑비卒졸卓탁南남博박卜복占점卯묘印인危위却각卵난卷권卽즉厚후原원去거參참及급友우反반叔숙取취受수口구古고句구叫규可가史사右우司사各각合합同동名명吐토向향君군吟음否부含함吳오吹취吻문吼후告고呑탄周주味미呵가呼호命명和화咎구咸함哀애哉재員원哭곡" +
            "哲철哺포唄패唆사唐당唯유唱창商상問문啓계善선喊함喚환喜희喪상單단嗟차嘆탄嘉가嘗상器기嚳곡嚴엄囊낭四사回회因인固고國국園원圓원圖도土토在재地지坎감坐좌坑갱坤곤坦탄垂수型형城성域역執집堂당堅견堪감報보場장塑소塔탑塗도塞새塵진塼전境경墓묘增증墨묵墻장墾간壁벽壓압" +
            "壘누壤양士사壯장壽수夏하夕석外외多다夜야夢몽大대天천太태夫부夭요失실奇기奏주契계奔분奪탈女여奴노奸간好호如여妃비妄망妓기妖요妙묘妻처始시姑고姓성姜강威위婢비婦부媒매嫉질子자孑혈孔공字자孝효孟맹孤고孫손學학宇우守수安안宋송完완宗종官관宙주定정宜의客객宣선室실" +
            "宮궁宰재家가容용宿숙寅인密밀富부寐매寒한察찰寡과寤오實실寫사寬관寶보寸촌寺사射사將장尊존對대小소少소尙상尸시尺척尾미尿요居거屈굴屋옥屠도履이屬속山산岐기岡강岳악峨아峰봉島도川천州주巢소工공左좌巧교巨거巫무差차己기巳사巷항市시布포帛백師사帶대常상幕막幣폐干간" +
            "平평年연幻환幾기床상序서底저府부度도庫고康강庸용廣광廬여廳청建건式식弓궁引인弘홍弟제弧호弱약張장强강彌미彙휘形형彩채影영役역彼피往왕待대律율後후徐서徒도得득徙사從종復복循순微미德덕心심必필忌기忍인志지忘망忠충快쾌念염忿분怏앙怒노思사急급性성怨원怪괴恃시恐공" +
            "恤휼恥치恨한恩은恭공息식悅열悔회悛전悠유患환情정惑혹惠혜惡악想상愁수愈유愎퍅意의愕악愚우愛애感감慊겸態태慨개慮여慶경慾욕憂우憐연憑빙憤분憲헌懇간應응懲징懷회懸현懼구懿의戀연戈과戌술成성我아戒계戞알截절戰전戱희戴대戶호房방所소扇선手수才재打타托탁承승技기投투" +
            "抗항折절抱포拍박拒거拓척拔발拘구拙졸括괄持지按안挑도挫좌振진捉착捨사捲권捷첩授수掌장排배掘굴推추描묘揭게援원搔소搖요搾착摸모撒살撓요撞당撥발撫무擇택擊격操조擒금擔담擧거擲척擺파攪교攬남支지改개攻공放방政정故고敎교救구敗패敞창敢감散산敬경敵적數수斂염文문斗두" +
            "料요斥척斧부斬참斯사新신斷단方방於어施시旋선族족旗기旣기日일旨지旬순旭욱昇승昌창明명昏혼易역昔석星성映영春춘昧매是시時시晝주晩만景경智지暑서暗암暮모曆역曖애曠광曰왈曲곡書서曺조最최會회月월有유朋붕服복望망朝조期기木목未미末말本본杏행材재杖장杜두杞기束속杯배" +
            "東동松송板판枉왕枕침林임果과枝지枳지柏백染염柔유柯가柱주柳유栢백株주核핵根근格격桃도案안桑상梁양梅매條조梨이梵범棄기棟동森삼棺관楊양楚초業업極극楷해楸추槃반槐괴槪개槽조樂낙樓누標표模모樹수橋교橘귤機기橫횡權권欺기款관歇헐歌가歎탄歡환止지正정此차步보武무歲세" +
            "歸귀死사殘잔殷은殺살殿전母모毛모氏씨民민氣기水수氷빙求구汗한汝여江강池지汨골汲급決결沈침沒몰沙사沫말河하治치泊박法법波파泣읍泥이泳영洋양洞동津진洵순洽흡派파流유浦포浩호浪낭浮부海해涅열涉섭淆효淑숙淚누淨정淮회深심混혼淸청添첨減감渦와測측港항渲선渴갈湖호湧용" +
            "湯탕源원溫온溶용滿만漁어漢한漫만漱수漸점潔결潟석潭담潮조激격濁탁濟제濩호瀉사瀾난灌관火화炎염炙자炭탄烏오烹팽焉언焚분無무焦초然연煙연煞살照조煩번熟숙熱열燈등燕연營영燥조爐노爭쟁爲위父부片편版판牙아牛우牢뇌牧목物물特특牽견犬견犯범狀상狐호狗구猫묘猶유猿원獄옥" +
            "獅사獨독獸수玄현玉옥王왕玲영珍진珪규現현球구理이琢탁琴금瑟슬璧벽環환璽새瓏농瓜과瓦와甘감甚심生생産산用용田전由유甲갑申신男남界계畏외略약番번畫화異이畵화當당畿기疎소疑의疫역疲피疹진疾질病병痒양痛통痲마痴치痼고癡치登등發발白백百백的적皆개皇황皓호皮피益익盜도" +
            "盡진監감盤반目목盲맹直직相상盾순省성眉미看간眞진眠면眼안着착睛정睡수瞳동瞼검瞿구矛모知지短단矯교石석砂사破파硏연碎쇄碑비碧벽磁자磋차磨마磬경礁초示시社사祇기祖조祝축神신票표祭제禁금禍화福복禮예秀수私사秋추科과秦진移이稀희稅세程정稍초稚치種종稽계稿고穀곡積적" +
            "穴혈究구空공穽정穿천突돌窓창窮궁立입竝병童동竭갈端단競경竹죽竿간笑소笙생笛적符부第제筆필等등筋근策책箕기算산管관節절篇편築축簞단簡간簪잠米미粉분精정糊호糟조糠강約약紅홍紋문納납紗사紘굉紙지紛분素소索색細세紺감終종組조結결絡낙給급統통絲사絶절經경綠녹維유綱강" +
            "網망綽작緊긴線선緣연編편緯위縛박縟욕縣현縫봉縱종繁번繩승纓영纖섬缺결罔망罫괘置치署서羅나羊양美미羞수群군義의羽우翁옹習습翟적翠취翼익老노者자而이耕경耳이耽탐聖성聞문聰총聲성職직聽청肉육肋늑肝간股고肥비育육胃위背배胞포胥서能능脣순脾비腑부腦뇌腰요腸장腹복腺선" +
            "膏고膚부膠교膽담膾회臟장臣신臥와自자臭취至지致치臺대興흥舊구舌설舍사舞무舟주般반船선良양色색艾애芒망花화芳방苔태苛가若약苦고英영茂무茅모茶다草초荷하莫막菊국菜채華화菽숙萊내萬만落낙葉엽董동葬장蒼창蓋개蓬봉蓮연蔑멸蔭음蕩탕薄박薦천薩살薪신藉자藍남藝예藥약蘇소" +
            "蘭난虎호處처虛허虧휴蚊문蚌방蛇사蛙와蜀촉蜚비蜜밀蝸와螂낭螢형螳당蟄칩蟬선蠶잠血혈衆중行행術술街가衙아衢구衣의表표衾금袍포袖수裁재裏이補보裝장裳상製제襄양西서要요見견規규覓멱視시親친覺각覽남觀관角각解해觴상觸촉言언計계討토訓훈記기訛와訪방設설許허詩시話화誅주" +
            "誇과誌지認인語어誠성誣무誤오說설誰수調조談담請청諍쟁論논諦체諫간諸제諾낙謀모謖속講강謠요謨모識식譚담議의譴견讀독變변讐수讓양讖참谷곡豆두象상貞정負부貧빈貨화貪탐貫관責책貴귀買매貸대費비貼첩貿무賀하賊적賑진賞상賢현賤천賦부質질賻부赤적走주起기越월趙조趨추足족" +
            "路노躁조躍약身신車차軍군軒헌軟연軸축軾식載재輔보輕경輪윤轄할轅원轉전轍철辛신辨변辭사辯변辰진辱욕迎영迦가迭질述술迷미退퇴送송逆역逐축途도通통速속造조逢봉進진逸일遂수遇우遊유運운過과道도達달遠원適적遷천選선遺유還환邙망那나邦방邪사邰태邱구郊교郞낭郡군都도鄕향" +
            "鄧등酉유酊정酒주醉취醜추醵갹釋석里이重중野야量양金금釘정釜부針침鈴영鉉현鉛연鉤구銀은銅동銘명鋒봉錄녹錐추錘추錢전錦금鎭진鏡경鐘종鐵철鑑감長장門문開개閑한間간閣각關관防방阿아附부陋누降강限한院원除제陰음陳진陵능陶도陽양隔격隙극際제隨수隱은雀작雅아集집雙쌍雛추" +
            "雜잡離이難난雨우雪설雯문雲운電전霜상霧무霹벽靂역靄애靈영靑청靜정非비面면革혁靴화鞋혜鞏공韋위韓한韜도音음頃경順순領영頭두頸경題제顔안顚전顧고顯현風풍飄표飛비食식飮음飯반飽포養양餐찬餠병館관首수香향馬마駁박駑노駕가駟사駿준騁빙騎기騫건騷소驅구驗험驚경驢여驥기" +
            "骨골骸해髓수體체高고髢체髮발鬚수鬼귀魂혼魄백魏위魔마魚어魯노鮑포鯉이鯨경鰕하鰥환鳥조鳳봉鳴명鴛원鴦앙鴻홍鵬붕鶴학鷄계鷸휼鹵노麒기麗여麟인麥맥麻마黃황黑흑點점黨당黴미鼓고鼠서鼻비齋재齒치龍용";

        private static readonly Dictionary<char, string> HanjaReadings = BuildReadings();

        /// <summary>임베드된 읽기 사전 글자 수 (검증용).</summary>
        internal static int ReadingCount => HanjaReadings.Count;

        private static Dictionary<char, string> BuildReadings()
        {
            var map = new Dictionary<char, string>(PACKED.Length / 2);
            for (int i = 0; i + 1 < PACKED.Length; i += 2)
                map[PACKED[i]] = PACKED[i + 1].ToString();
            return map;
        }

        /// <summary>
        /// 한자를 읽기로 치환(삭제가 아님). 사전에 없는 한자는 그대로 둔다. (js hanjaToReading 포팅)
        /// </summary>
        internal static string HanjaToReading(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? string.Empty;

            bool hasHanja = false;
            for (int i = 0; i < text!.Length; i++)
            {
                char c = text[i];
                if (c >= '一' && c <= '鿿') { hasHanja = true; break; }
            }
            if (!hasHanja) return text;

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                sb.Append(HanjaReadings.TryGetValue(c, out var r) ? r : c.ToString());
            }
            return sb.ToString();
        }

        private static readonly Regex QKeyStrip = new Regex(@"[^0-9a-zA-Z가-힣]", RegexOptions.Compiled);

        /// <summary>
        /// 질문 매칭 키: 한자를 읽기로 치환한 뒤 영숫자·한글만 남기고 소문자화. (js makeQKey 포팅)
        /// 사전에 없는 한자는 여기서 제외된다.
        /// </summary>
        internal static string MakeQKey(string? text)
        {
            return QKeyStrip.Replace(HanjaToReading(text ?? string.Empty), "").ToLowerInvariant();
        }

        // ----- 보기 번호순 재조립 (js parseOptions 포팅) -----

        private static readonly Regex TagRe =
            new Regex(@"\[\s*문제\s*\d*\s*\]|[-–]\s*매크로\s*방지\s*문제", RegexOptions.Compiled);

        // "1." 형태 보기 마커. 앞이 숫자/일부 영문자면 보기 번호로 보지 않는다(오탐 방지).
        private static readonly Regex MarkRe =
            new Regex(@"(?<![0-9extuan])([1-4])\s*[.．]\s*", RegexOptions.Compiled);

        private static readonly Regex WsRe = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex EdgeTrimRe = new Regex(@"^[\s|·\-]+|[\s|·\-]+$", RegexOptions.Compiled);

        internal struct ParsedOptions
        {
            /// <summary>번호순 [1,2,3,4] 보기. 1~4가 모두 또렷하지 않으면 null.</summary>
            public string[]? Options;
            /// <summary>첫 보기 마커 앞 문제 본문(공백 정리됨).</summary>
            public string Question;
            /// <summary>첫 보기 마커의 시작 위치. 보기 미검출 시 -1.</summary>
            public int FirstIndex;
        }

        internal static string StripTag(string? text) => TagRe.Replace(text ?? string.Empty, " ");

        /// <summary>
        /// 평문에서 보기 마커 1~4를 찾아 번호→텍스트로 복원. 1~4가 모두 한 번씩 나올 때만 인정한다.
        /// </summary>
        internal static ParsedOptions ParseOptions(string? rawText)
        {
            string text = StripTag(rawText);

            var marks = new List<(string Num, int S, int E)>();
            foreach (Match m in MarkRe.Matches(text))
                marks.Add((m.Groups[1].Value, m.Index, m.Index + m.Length));

            var seen = new Dictionary<string, (int S, int E)>();
            foreach (var mk in marks)
                if (!seen.ContainsKey(mk.Num)) seen[mk.Num] = (mk.S, mk.E);

            bool allFour = seen.Count == 4 &&
                           seen.ContainsKey("1") && seen.ContainsKey("2") &&
                           seen.ContainsKey("3") && seen.ContainsKey("4");
            if (!allFour)
            {
                return new ParsedOptions
                {
                    Options = null,
                    Question = WsRe.Replace(text, " ").Trim(),
                    FirstIndex = -1
                };
            }

            var order = new List<(string Num, int S, int E)>();
            foreach (var kv in seen) order.Add((kv.Key, kv.Value.S, kv.Value.E));
            order.Sort((a, b) => a.E.CompareTo(b.E));

            var opts = new Dictionary<string, string>();
            for (int j = 0; j < order.Count; j++)
            {
                int end = j + 1 < order.Count ? order[j + 1].S : text.Length;
                int len = end - order[j].E;
                if (len < 0) len = 0;
                string seg = text.Substring(order[j].E, len);
                seg = WsRe.Replace(seg, " ");
                seg = EdgeTrimRe.Replace(seg, "");
                opts[order[j].Num] = seg.Trim();
            }

            string q = WsRe.Replace(text.Substring(0, order[0].S), " ").Trim();
            return new ParsedOptions
            {
                Options = new[] { opts["1"], opts["2"], opts["3"], opts["4"] },
                Question = q,
                FirstIndex = order[0].S
            };
        }
    }
}
