using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// VoxelHuman — игра в стиле Teardown: воксельные люди и окружение разрушаются
// на кубики. Вся сцена строится кодом, сцена-пустышка достаточна.
// v0.5: поиграл сам и улучшил слабое — окружение (улица, здание, деревья,
// бочки), обрушение частей без опоры, покачивание людей, пыль и звуки ударов,
// вспышка и дым взрыва, HUD с прицелом и счётчиком разрушенных вокселей.
// v0.6: разрушения как на референсе пользователя — толстые стены здания с
// оранжевой кирпичной «начинкой», рваные края дыры, куча обломков на земле
// (не исчезают быстро), дробовик в руку (1 — молоток, 2 — дробовик), трава.
// v0.7: часть без опоры не рассыпается по одному вокселю, а отделяется и
// падает всей частью одним твёрдым куском с вращением (торс, кусок стены,
// ящик); при жёстком ударе об землю кусок раскалывается на обломки.
// v0.8: с отвалившимися кусками и обломками можно взаимодействовать дальше —
// молоток, дробовик и взрыв ломают упавшие куски на меньшие и крошат кучу
// обломков. Оптимизация: один коллайдер земли вместо сотен, тени легче,
// обрушение считается только по затронутой структуре, застывшие тела
// убираются из физики, пыль без rigidbody.
// v0.9: физика, логика разрушения и графика как в Teardown, свободное
// разрушение без миссий: свой уровень, машина и реквизит, бомба третьим
// инструментом (1 кувалда / 2 дробовик / 3 бомба), игрок сталкивается со
// стенами и ходит по обломкам — путь надо проламывать.
public class VoxelHumanGame : MonoBehaviour
{
    static readonly Dictionary<Color, Material> Mats = new Dictionary<Color, Material>();
    static Mesh _cube;

    const float Vox = 0.05f;          // размер вокселя человека, м
    const float EyeHeight = 1.7f;
    const float HammerReach = 3.6f;
    const float ChipRadius = 0.15f;   // молоток отламывает понемногу

    readonly List<GameObject> _humans = new List<GameObject>();
    readonly List<Transform> _voxels = new List<Transform>(); // все разрушаемые воксели
    readonly HashSet<Transform> _barrelVoxels = new HashSet<Transform>();
    readonly Dictionary<Transform, Transform> _voxelRoot = new Dictionary<Transform, Transform>();
    readonly List<BoxCollider> _hitBoxes = new List<BoxCollider>();
    readonly List<GameObject> _chunks = new List<GameObject>();
    readonly Dictionary<Transform, int> _rootVoxelCount = new Dictionary<Transform, int>();
    readonly List<AudioSource> _audio = new List<AudioSource>();
    GameObject _worldRoot;
    Camera _cam;
    Light _flash;
    int _destroyed;
    float _kick;
    bool _collapseQueued;
    readonly HashSet<Transform> _pendingCollapseRoots = new HashSet<Transform>();

    // Игрок
    Vector3 _playerPos = new Vector3(5.2f, 0f, 11.2f); // старт у машины
    float _velY;
    bool _grounded = true;
    float _yaw = 196f, _pitch = -2f;
    bool _locked;

    // Оружие: 1 — молоток, 2 — дробовик
    Transform _hammer;
    float _swingT = 1f;               // 1 = покой
    bool _swingHitDone;
    float _swingCooldown;
    Transform _shotgun;
    Transform _pump;
    int _weapon = 1;
    float _shotCooldown;
    float _recoil;                    // отдача дробовика 0..1

    // Обломки лежат кучей и не исчезают быстро; старые убираем по лимиту.
    // По куче можно бить дальше: молоток и дробь крошат обломки, взрыв
    // поднимает их в воздух.
    readonly List<GameObject> _debris = new List<GameObject>();
    const int DebrisLimit = 1500;
    const int ChunkLimit = 160;

    // Пыль и дым — лёгкие частицы без физики (раньше у каждой был rigidbody).
    class Particle
    {
        public GameObject Go;
        public Vector3 Vel;
        public Vector3 Scale;
        public float Age, Life, Gravity;
    }
    readonly List<Particle> _particles = new List<Particle>();

    bool _shotMode;
    bool _shotHud;
    AudioClip _sndThud, _sndCrack, _sndBoom, _sndPop, _sndShot;
    AudioClip _sndBeep;

    string _message = "";
    float _messageUntil;
    Vector3 _carPos = new Vector3(7.2f, 0f, 9.6f);
    int _bombs = 6;
    int _shells = 14;
    Transform _bombTool;
    float _bombThrowT = 1f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (FindObjectOfType<VoxelHumanGame>() == null)
            new GameObject("VoxelHumanGame").AddComponent<VoxelHumanGame>();
    }

    void Start()
    {
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1; // без лимита FPS
        Application.runInBackground = true;
        // Физика полегче: кускам не нужен точный солвер, а хитбоксы на слое 6
        // вообще не сталкиваются с телами (только ловят рейкасты) — раньше на
        // каждый обломок вешались IgnoreCollision по всем хитбоксам.
        Physics.defaultSolverIterations = 6;
        Physics.defaultSolverVelocityIterations = 1;
        Physics.sleepThreshold = 0.35f;
        Physics.IgnoreLayerCollision(6, 0, true);
        Physics.IgnoreLayerCollision(6, 6, true);
        MakeSounds();
        BuildWorld();
        SpawnHumans();
        BuildWeapons();
        ParseArgs();
    }

    void ParseArgs()
    {
        var args = System.Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-shot" && i + 2 < args.Length)
            {
                _shotMode = true;
                float delay = float.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 1f;
                string mode = i + 3 < args.Length ? args[i + 3] : "hit";
                StartCoroutine(Shot(delay, args[i + 2], mode));
            }
        }
    }

    // Кадры для проверки: overview / hit / boom / close / ref.
    IEnumerator Shot(float delay, string path, string mode)
    {
        if (mode == "bomb")
        {
            // Свободное разрушение: HUD инструментов, бомба в руке и в полёте.
            _shotHud = true;
            _playerPos = new Vector3(3.4f, 0f, 5.6f);
            _yaw = 205f; _pitch = 4f;
            Equip(3);
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.7f);
            ThrowBomb();
            yield return new WaitForSeconds(0.55f);
        }
        else if (mode == "ref")
        {
            // Как на референсе: дыра в жёлтой стене, куча обломков, дробовик.
            foreach (var h in _humans) if (h) h.SetActive(false);
            _playerPos = new Vector3(0.6f, 0f, -1.7f);
            _yaw = 176f; _pitch = 1f;
            Equip(2);
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.7f);
            FireShotgun();
            yield return new WaitForSeconds(0.3f);
            ExplodeAt(new Vector3(1.0f, 1.55f, -7.9f), 1.6f, 4.2f);
            _recoil = 0.65f;
            yield return new WaitForSeconds(1.5f);
            _recoil = 0.25f;
        }
        else if (mode == "chunk")
        {
            // Торс падает всей частью одним куском: отбиваем ноги центральному.
            for (int i = 0; i < _humans.Count; i++)
                if (_humans[i]) _humans[i].SetActive(i == 4);
            _playerPos = new Vector3(1.45f, 0.10f, 1.05f);
            _yaw = 209f; _pitch = 3f;
            Equip(1);
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.6f);
            _swingT = 0f; _swingHitDone = true;
            Chip(new Vector3(0f, 0.34f, -1.5f), 0.50f);
            Dust(new Vector3(0f, 0.45f, -1.5f), new Color(0.30f, 0.30f, 0.38f), 14);
            yield return new WaitForSeconds(0.34f);
        }
        else if (mode == "chunkhit")
        {
            // Упавший кусок можно ломать дальше: торс упал, бьём по нему.
            for (int i = 0; i < _humans.Count; i++)
                if (_humans[i]) _humans[i].SetActive(i == 4);
            _playerPos = new Vector3(1.45f, 0.10f, 1.05f);
            _yaw = 209f; _pitch = 3f;
            Equip(1);
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.6f);
            Chip(new Vector3(0f, 0.34f, -1.5f), 0.50f);
            yield return new WaitForSeconds(1.6f); // торс упал и лёг
            ChunkBody body = null;
            foreach (var c in _chunks)
                if (c && c.GetComponent<ChunkBody>() != null)
                    body = c.GetComponent<ChunkBody>();
            Vector3 at = body != null ? body.transform.position : new Vector3(0f, 0.4f, -1.5f);
            _playerPos = at + new Vector3(1.35f, 0.05f, 1.95f);
            Vector3 dir = (at + Vector3.up * 0.1f)
                - (_playerPos + Vector3.up * EyeHeight);
            _yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
            _pitch = -Mathf.Asin(dir.normalized.y) * Mathf.Rad2Deg;
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.5f);
            _swingT = 0f; _swingHitDone = true;
            Vector3 hitAt = at;
            if (body != null && body.Voxels.Count > 0)
            {
                float bd = float.MaxValue;
                foreach (var tr in body.Voxels)
                {
                    if (tr == null) continue;
                    float d = (tr.position - (at + Vector3.up * 0.25f)).sqrMagnitude;
                    if (d < bd) { bd = d; hitAt = tr.position; }
                }
            }
            Chip(hitAt, 0.24f);
            Dust(hitAt, new Color(0.85f, 0.45f, 0.25f), 16);
            yield return new WaitForSeconds(0.13f);
        }
        else
        if (mode == "overview")
        {
            _playerPos = new Vector3(10.8f, 4.6f, 14.2f);
            _yaw = 222f; _pitch = 18f;
            Equip(0);
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.8f);
        }
        else if (mode == "boom")
        {
            _playerPos = new Vector3(3.4f, 0.6f, 6.8f);
            _yaw = 202f; _pitch = 8f;
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.6f);
            ExplodeAt(new Vector3(0f, 1.0f, 0f), 2.6f, 13f);
            yield return new WaitForSeconds(0.45f);
        }
        else if (mode == "close")
        {
            _playerPos = new Vector3(0.75f, 0f, 1.55f);
            _yaw = 180f + 24f; _pitch = 2f;
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.8f);
        }
        else // hit
        {
            _playerPos = new Vector3(0.55f, 0f, 2.7f);
            _yaw = 180f + 12f; _pitch = 5f;
            ApplyCamera(0f);
            yield return new WaitForSeconds(0.6f);
            _swingT = 0f; _swingHitDone = false;
            yield return new WaitForSeconds(0.14f);
            Chip(new Vector3(0f, 1.25f, 0.1f), ChipRadius);
            yield return new WaitForSeconds(Mathf.Max(0.05f, delay));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        ScreenCapture.CaptureScreenshot(path);
        yield return new WaitForSeconds(0.5f);
        Application.Quit();
    }

    static Material Mat(Color c)
    {
        if (!Mats.TryGetValue(c, out var m))
        {
            var baseMat = Resources.Load<Material>("VoxelMat");
            m = baseMat != null ? new Material(baseMat) : new Material(Shader.Find("Standard"));
            m.color = c;
            m.SetFloat("_Glossiness", 0f);
            m.SetFloat("_Metallic", 0f);
            m.enableInstancing = true;
            Mats[c] = m;
        }
        return m;
    }

    static GameObject Cube(Vector3 pos, Vector3 scale, Color color, Transform parent,
        bool castShadow = true, bool receiveShadow = true)
    {
        if (_cube == null)
        {
            var tmp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _cube = tmp.GetComponent<MeshFilter>().sharedMesh;
            Destroy(tmp);
        }
        var go = new GameObject("vox");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        go.transform.localScale = scale;
        go.AddComponent<MeshFilter>().sharedMesh = _cube;
        var renderer = go.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = Mat(color);
        if (!castShadow)
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        renderer.receiveShadows = receiveShadow;
        return go;
    }

    // Разрушаемый воксель: без коллайдера, пока целый (производительность),
    // физику получает только когда отломился.
    GameObject VoxelBlock(Transform parent, Vector3 pos, float size, Color color)
    {
        var go = Cube(pos, Vector3.one * size, color, parent);
        _voxels.Add(go.transform);
        var root = parent;
        while (root.parent != null && root.parent != _worldRoot.transform) root = root.parent;
        _rootVoxelCount.TryGetValue(root, out int n);
        _rootVoxelCount[root] = n + 1;
        _voxelRoot[go.transform] = root;
        return go;
    }

    // ---------- Звуки: синтезируем кодом, файлов не нужно ----------
    void MakeSounds()
    {
        _sndThud = Synth(0.18f, (t, rnd) =>
            Mathf.Sin(t * 2f * Mathf.PI * (90f - t * 220f)) * Mathf.Exp(-t * 26f) * 0.9f
            + (rnd * 2f - 1f) * Mathf.Exp(-t * 60f) * 0.25f);
        _sndCrack = Synth(0.22f, (t, rnd) =>
            (rnd * 2f - 1f) * Mathf.Exp(-t * 30f) * (0.5f + 0.5f * Mathf.Sin(t * 300f)));
        _sndBoom = Synth(0.9f, (t, rnd) =>
            Mathf.Sin(t * 2f * Mathf.PI * (70f - t * 45f)) * Mathf.Exp(-t * 5f)
            + (rnd * 2f - 1f) * Mathf.Exp(-t * 7f) * 0.7f);
        _sndPop = Synth(0.08f, (t, rnd) =>
            Mathf.Sin(t * 2f * Mathf.PI * (300f + t * 900f)) * Mathf.Exp(-t * 55f) * 0.5f);
        _sndShot = Synth(0.55f, (t, rnd) =>
            (rnd * 2f - 1f) * Mathf.Exp(-t * 16f)
            + Mathf.Sin(t * 2f * Mathf.PI * (95f - t * 90f)) * Mathf.Exp(-t * 11f) * 0.9f);
        _sndBeep = Synth(0.09f, (t, rnd) =>
            Mathf.Sin(t * 2f * Mathf.PI * 1560f) * Mathf.Exp(-t * 28f) * 0.5f);
        for (int i = 0; i < 8; i++)
        {
            var src = gameObject.AddComponent<AudioSource>();
            src.playOnAwake = false;
            _audio.Add(src);
        }
    }

    static AudioClip Synth(float seconds, System.Func<float, float, float> wave)
    {
        int rate = 22050;
        int n = (int)(seconds * rate);
        var data = new float[n];
        var rng = new System.Random(12345);
        float smooth = 0f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)rate;
            float rnd = (float)rng.NextDouble();
            smooth = Mathf.Lerp(smooth, rnd, 0.35f); // сглаженный шум = глуше
            data[i] = Mathf.Clamp(wave(t, smooth), -1f, 1f);
        }
        var clip = AudioClip.Create("synth", n, 1, rate, false);
        clip.SetData(data, 0);
        return clip;
    }

    void Play(AudioClip clip, float volume, float pitch = 1f)
    {
        foreach (var src in _audio)
        {
            if (src.isPlaying) continue;
            src.clip = clip;
            src.volume = volume;
            src.pitch = pitch * Random.Range(0.92f, 1.08f);
            src.Play();
            return;
        }
    }

    // ---------- Мир: улица в духе Teardown ----------
    void BuildWorld()
    {
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.46f, 0.52f, 0.66f);
        RenderSettings.ambientEquatorColor = new Color(0.42f, 0.40f, 0.36f);
        RenderSettings.ambientGroundColor = new Color(0.28f, 0.26f, 0.21f);
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.74f, 0.82f, 0.92f);
        RenderSettings.fogStartDistance = 22f;
        RenderSettings.fogEndDistance = 68f;
        QualitySettings.shadowResolution = ShadowResolution.High;
        QualitySettings.shadowDistance = 36f;
        QualitySettings.shadowCascades = 2;
        if (GameObject.Find("Sun") == null)
        {
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.28f;
            sun.color = new Color(1f, 0.95f, 0.85f);
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.88f;
            sun.transform.rotation = Quaternion.Euler(50f, -38f, 0f);
        }
        if (_flash == null)
        {
            _flash = new GameObject("Flash").AddComponent<Light>();
            _flash.type = LightType.Point;
            _flash.color = new Color(1f, 0.72f, 0.38f);
            _flash.range = 12f;
            _flash.intensity = 0f;
        }

        _cam = Camera.main;
        if (_cam == null) _cam = new GameObject("Camera").AddComponent<Camera>();
        _cam.tag = "MainCamera";
        _cam.backgroundColor = new Color(0.62f, 0.76f, 0.94f);
        _cam.clearFlags = CameraClearFlags.SolidColor;
        _cam.fieldOfView = 78f;
        _cam.nearClipPlane = 0.04f;
        _cam.farClipPlane = 160f;
        if (_cam.GetComponent<AudioListener>() == null)
            _cam.gameObject.AddComponent<AudioListener>();
        ApplyCamera(0f);

        foreach (var c in _chunks) if (c) Destroy(c);
        _chunks.Clear();
        foreach (var d in _debris) if (d) Destroy(d);
        _debris.Clear();
        foreach (var pt in _particles) if (pt.Go) Destroy(pt.Go);
        _particles.Clear();
        _pendingCollapseRoots.Clear();
        if (_worldRoot) Destroy(_worldRoot);
        _worldRoot = new GameObject("World");
        _voxels.RemoveAll(t => t == null || !t.IsChildOf(_worldRoot.transform) && t.parent == null);
        _voxels.Clear();
        _barrelVoxels.Clear();
        _rootVoxelCount.Clear();
        _voxelRoot.Clear();
        _hitBoxes.Clear();
        var world = _worldRoot.transform;

        BuildGround(world);
        BuildBuilding(world);
        BuildGrass(world);
        BuildTrees(world);
        BuildClouds(world);

        // Ящики из вокселей 0,1 м — пирамида слева. Каждая структура — свой
        // под-корень: обрушение считается только по ней, а не по всему миру.
        var crates = SubRoot(world, "Crates");
        var wood = new Color(0.62f, 0.45f, 0.28f);
        var woodDark = new Color(0.48f, 0.34f, 0.20f);
        for (int i = 0; i < 3; i++)
        for (int j = 0; j <= i; j++)
            VoxelCrate(crates, new Vector3(-4.8f + i * 0.62f, 0.3f + j * 0.62f, -1.5f), 0.6f, wood, woodDark);
        // Кирпичная стена справа
        var wallRoot = SubRoot(world, "BrickWall");
        var brick = new Color(0.62f, 0.30f, 0.24f);
        var brickDark = Color.Lerp(brick, Color.black, 0.10f);
        var mortar = new Color(0.78f, 0.74f, 0.68f);
        for (int x = 0; x < 32; x++)
        for (int y = 0; y < 20; y++)
        {
            Color c = y % 5 == 4 ? mortar : ((x + y) & 1) == 0 ? brick : brickDark;
            VoxelBlock(wallRoot, new Vector3(3.6f + x * 0.1f, 0.05f + y * 0.1f, -2.4f), 0.1f, c);
        }
        // Красные бочки: взрываются, если их разбить
        BuildBarrel(world, new Vector3(-3.4f, 0f, 1.8f));
        BuildBarrel(world, new Vector3(-2.75f, 0f, 2.15f));
        BuildBarrel(world, new Vector3(4.6f, 0f, 0.6f));
        // Фонарный столб
        BuildLamp(world, new Vector3(6.2f, 0f, 3.4f));
        BuildLamp(world, new Vector3(-6.2f, 0f, 3.4f));

        BuildEscapeCar(world);
        BuildProps(world);
        _bombs = 6;
        _shells = 14;
        AddHitBox(world, new Vector3(-4.2f, 0.9f, -1.5f), new Vector3(2.2f, 1.9f, 0.8f));
        AddHitBox(world, new Vector3(5.15f, 1.0f, -2.4f), new Vector3(3.3f, 2.1f, 0.3f));
        AddHitBox(world, new Vector3(0f, 2.2f, -7.8f), new Vector3(15f, 4.6f, 0.7f));
    }

    static Transform SubRoot(Transform world, string name)
    {
        var go = new GameObject(name);
        go.transform.SetParent(world, false);
        return go.transform;
    }

    void BuildGround(Transform world)
    {
        var asphalt = new Color(0.23f, 0.23f, 0.25f);
        var asphalt2 = new Color(0.245f, 0.245f, 0.26f);
        var sidewalk = new Color(0.58f, 0.57f, 0.54f);
        var sidewalk2 = new Color(0.565f, 0.555f, 0.525f);
        var grass = new Color(0.40f, 0.62f, 0.30f);
        var grass2 = new Color(0.385f, 0.60f, 0.29f);
        var line = new Color(0.92f, 0.90f, 0.82f);
        for (int x = -22; x < 22; x++)
        for (int z = -16; z < 20; z++)
        {
            Color c;
            if (z >= 5) // дорога спереди, с разметкой
                c = z == 8 && (x & 1) == 0 ? line : Shade(asphalt, x * 31 + z * 17);
            else if (z >= 3) // тротуар
                c = Shade(sidewalk, x * 31 + z * 17);
            else // газон, где стоят люди
                c = Shade(grass, x * 31 + z * 17);
            Cube(new Vector3(x + 0.5f, -0.25f, z + 0.5f), new Vector3(1f, 0.5f, 1f), c, world,
                castShadow: false);
        }
        // Один коллайдер земли вместо 728 — физика заметно легче.
        var ground = new GameObject("ground");
        ground.transform.SetParent(world, false);
        ground.transform.localPosition = new Vector3(0f, -0.25f, 1f);
        ground.AddComponent<BoxCollider>().size = new Vector3(44f, 0.5f, 36f);
    }

    // Оттенок по хэшу: квантуем, чтобы не плодить материалы.
    static Color Shade(Color c, int seed)
    {
        int h = (seed * 73856093) ^ (seed >> 3) * 19349663;
        float f = new[] { 0.94f, 0.97f, 1f, 1.04f }[(h & 0x7fffffff) % 4];
        return new Color(Mathf.Clamp01(c.r * f), Mathf.Clamp01(c.g * f),
            Mathf.Clamp01(c.b * f), c.a);
    }

    // Здание сзади, как на референсе: жёлтые стены, серый цоколь, окна с
    // коричневыми рамами, красная дверь справа. Стены ТОЛСТЫЕ, три слоя
    // вокселей 0,2 м: снаружи штукатурка, внутри оранжевый кирпич, изнутри
    // светлая стена — дыра от взрыва показывает «начинку» с рваными краями.
    void BuildBuilding(Transform world)
    {
        world = SubRoot(world, "Building");
        var wall = new Color(1.0f, 0.90f, 0.58f);
        var baseGrey = new Color(0.72f, 0.72f, 0.70f);
        var glass = new Color(0.42f, 0.58f, 0.72f);
        var glassDark = new Color(0.28f, 0.42f, 0.58f);
        var frame = new Color(0.42f, 0.24f, 0.14f);
        var door = new Color(0.80f, 0.14f, 0.16f);
        var brick = new Color(0.85f, 0.46f, 0.20f);
        var brickDark = new Color(0.66f, 0.33f, 0.16f);
        var mortar = new Color(0.86f, 0.66f, 0.46f);
        var inner = new Color(0.76f, 0.78f, 0.70f);
        var dark = new Color(0.15f, 0.14f, 0.13f);
        var roof = new Color(0.45f, 0.28f, 0.22f);
        const float s = 0.2f;
        // Окна: x, y, ширина, высота в вокселях
        var windows = new[]
        {
            new Vector4(4, 15, 10, 8), new Vector4(52, 15, 10, 8),
            new Vector4(9, 8, 6, 6), new Vector4(22, 16, 8, 7),
            new Vector4(36, 16, 8, 7),
        };
        for (int x = 0; x < 72; x++)
        for (int y = 0; y < 24; y++)
        {
            float wx = -7.2f + x * s;
            float wy = 0.1f + y * s;
            int seed = x * 131 + y * 17;
            bool isDoor = y < 11 && x >= 18 && x <= 23;
            bool doorFrame = y < 12 && (x == 17 || x == 24) || y == 11 && x >= 18 && x <= 23;
            bool isWindow = false, windowFrame = false;
            foreach (var w in windows)
            {
                int lx = x - (int)w.x, ly = y - (int)w.y;
                if (lx < 0 || ly < 0 || lx >= (int)w.z || ly >= (int)w.w) continue;
                isWindow = true;
                windowFrame = lx == 0 || ly == 0 || lx == (int)w.z - 1 || ly == (int)w.w - 1
                    || lx == (int)w.z / 2 || ly == (int)w.w / 2;
            }
            // Наружный слой
            Color outer = y < 5 ? Shade(baseGrey, seed) : Shade(wall, seed);
            if (isWindow) outer = windowFrame ? frame : Shade((x + y) % 3 == 0 ? glassDark : glass, seed);
            if (isDoor) outer = Shade(door, seed);
            if (doorFrame) outer = frame;
            VoxelBlock(world, new Vector3(wx, wy, -7.6f), s, outer);
            // Кирпичная «начинка»
            Color core = y % 3 == 2 ? Shade(mortar, seed)
                : Shade((x + y) % 4 == 0 ? brickDark : brick, seed);
            if (isWindow || isDoor) core = dark;
            VoxelBlock(world, new Vector3(wx, wy, -7.8f), s, core);
            VoxelBlock(world, new Vector3(wx, wy, -8.0f), s,
                isWindow || isDoor ? dark : Shade(core, seed + 7));
            // Внутренний слой
            Color inside = isWindow || isDoor ? dark : Shade(inner, seed);
            VoxelBlock(world, new Vector3(wx, wy, -8.2f), s, inside);
        }
        // Комната за стеной: задняя стена, пол и мебель видны сквозь дыру
        Cube(new Vector3(0f, 2.4f, -9.7f), new Vector3(15f, 4.8f, 0.2f),
            new Color(0.70f, 0.66f, 0.56f), world);
        Cube(new Vector3(0f, -0.06f, -8.95f), new Vector3(15f, 0.12f, 1.7f),
            new Color(0.55f, 0.42f, 0.30f), world);
        Cube(new Vector3(-1.6f, 0.45f, -8.9f), new Vector3(1.6f, 0.9f, 0.7f),
            new Color(0.48f, 0.34f, 0.22f), world);
        Cube(new Vector3(0.6f, 0.3f, -9.1f), new Vector3(0.7f, 0.6f, 0.7f),
            new Color(0.62f, 0.45f, 0.28f), world);
        var roomLight = new GameObject("RoomLight").AddComponent<Light>();
        roomLight.type = LightType.Point;
        roomLight.color = new Color(1f, 0.82f, 0.60f);
        roomLight.intensity = 0.40f;
        roomLight.range = 5.5f;
        roomLight.transform.position = new Vector3(1.0f, 3.1f, -8.7f);
        // Крыша и карниз (не разрушаются, чтобы фасад не падал целиком от чиха)
        Cube(new Vector3(0f, 4.95f, -8.1f), new Vector3(15f, 0.3f, 2.2f), roof, world);
        Cube(new Vector3(0f, 4.72f, -7.45f), new Vector3(15f, 0.16f, 0.5f),
            new Color(0.92f, 0.90f, 0.86f), world);
    }


    // Машина на дороге: воксельный кузов 0,1 м, разрушается как всё.
    void BuildEscapeCar(Transform world)
    {
        var car = SubRoot(world, "EscapeCar");
        var body = new Color(0.16f, 0.42f, 0.78f);
        var bodyDark = Color.Lerp(body, Color.black, 0.22f);
        var glass = new Color(0.35f, 0.52f, 0.68f);
        var tyre = new Color(0.10f, 0.10f, 0.11f);
        var hub = new Color(0.75f, 0.76f, 0.78f);
        const float s = 0.1f;
        // Кузов: длина по x 4,2 м, ширина 1,8 м, только оболочка
        for (int x = 0; x < 42; x++)
        for (int y = 0; y < 8; y++)
        for (int z = 0; z < 18; z++)
        {
            bool shell = x == 0 || x == 41 || y == 0 || y == 7 || z == 0 || z == 17;
            if (!shell) continue;
            if (y < 2 && (x < 4 || x > 37)) continue; // колёсные арки
            Color c = y == 7 ? bodyDark : Shade(body, x * 31 + y * 7 + z);
            VoxelBlock(car, _carPos + new Vector3(-2.1f + x * s, 0.35f + y * s, -0.9f + z * s), s, c);
        }
        // Кабина со стёклами
        for (int x = 0; x < 22; x++)
        for (int y = 0; y < 7; y++)
        for (int z = 0; z < 16; z++)
        {
            bool shell = x == 0 || x == 21 || y == 6 || z == 0 || z == 15;
            if (!shell) continue;
            Color c = y == 6 ? bodyDark : (z == 0 || z == 15 || x == 0 || x == 21)
                ? Shade(glass, x * 13 + y) : body;
            VoxelBlock(car, _carPos + new Vector3(-1.15f + x * s, 1.15f + y * s, -0.8f + z * s), s, c);
        }
        // Колёса, фары, бамперы
        foreach (var wx in new[] { -1.45f, 1.45f })
        foreach (var wz in new[] { -0.92f, 0.92f })
        {
            for (int y = -3; y <= 3; y++)
            for (int dx = -3; dx <= 3; dx++)
            {
                if (dx * dx + y * y > 11) continue;
                VoxelBlock(car, _carPos + new Vector3(wx + dx * s, 0.34f + y * s, wz), s,
                    dx == 0 && y == 0 ? hub : tyre);
            }
        }
        foreach (var wz in new[] { -0.6f, 0.6f })
        {
            VoxelBlock(car, _carPos + new Vector3(2.16f, 0.78f, wz), 0.16f,
                new Color(1f, 0.94f, 0.70f));
            VoxelBlock(car, _carPos + new Vector3(-2.16f, 0.78f, wz), 0.16f,
                new Color(0.85f, 0.16f, 0.14f));
        }
        AddHitBox(world, _carPos + Vector3.up * 0.85f, new Vector3(4.4f, 1.8f, 2.0f));
    }

    // Реквизит уровня: вывеска, забор, конусы, мусорный контейнер, палеты,
    // стеллажи внутри склада — детали вокселями 0,1 м как в Teardown.
    void BuildProps(Transform world)
    {
        // Вывеска «СКЛАД» воксельными буквами на фасаде
        var sign = new Color(0.92f, 0.30f, 0.18f);
        string[] rows =
        {
            "01110 10001 00110 01110 01110",
            "10001 10010 01010 10001 01010",
            "10000 11100 01010 11111 01010",
            "10001 10010 10001 10001 11111",
            "01110 10001 10001 10001 10001",
        };
        for (int y = 0; y < rows.Length; y++)
        for (int x = 0; x < rows[y].Length; x++)
            if (rows[y][x] == '1')
                Cube(new Vector3(1.45f - x * 0.1f, 4.35f - y * 0.1f, -7.42f),
                    Vector3.one * 0.1f, sign, world, castShadow: false);
        // Забор по бокам двора с воротами спереди
        var fence = SubRoot(world, "Fence");
        var post = new Color(0.45f, 0.46f, 0.48f);
        var mesh = new Color(0.62f, 0.64f, 0.66f);
        for (int i = 0; i <= 24; i++)
        {
            float z = -7f + i * 0.5f;
            foreach (float fx in new[] { -9.5f, 9.5f })
            {
                if (i % 4 == 0)
                    for (int y = 0; y < 18; y++)
                        VoxelBlock(fence, new Vector3(fx, 0.05f + y * 0.1f, z), 0.1f, post);
                else
                    for (int y = 1; y < 18; y++)
                        VoxelBlock(fence, new Vector3(fx, 0.05f + y * 0.1f, z), 0.1f, mesh);
            }
        }
        // Конусы на дороге
        var cone = new Color(0.95f, 0.45f, 0.12f);
        foreach (var at in new[]
            { new Vector3(3.2f, 0f, 6.4f), new Vector3(4.4f, 0f, 7.4f),
              new Vector3(-2.6f, 0f, 6.8f), new Vector3(9.8f, 0f, 8.2f) })
        {
            var root = SubRoot(world, "Cone");
            for (int y = 0; y < 6; y++)
            {
                int r = 3 - y / 2;
                for (int x = -r; x <= r; x++)
                for (int z = -r; z <= r; z++)
                {
                    if (Mathf.Abs(x) != r && Mathf.Abs(z) != r) continue;
                    VoxelBlock(root, at + new Vector3(x * 0.07f, 0.04f + y * 0.08f, z * 0.07f),
                        0.08f, y == 3 ? Color.white : cone);
                }
            }
        }
        // Мусорный контейнер справа
        var dump = SubRoot(world, "Dumpster");
        var green = new Color(0.18f, 0.42f, 0.28f);
        var greenDark = Color.Lerp(green, Color.black, 0.25f);
        for (int x = 0; x < 20; x++)
        for (int y = 0; y < 12; y++)
        for (int z = 0; z < 11; z++)
        {
            bool shell = x == 0 || x == 19 || y == 0 || y == 11 || z == 0 || z == 10;
            if (!shell) continue;
            VoxelBlock(dump, new Vector3(7.6f + x * 0.1f, 0.05f + y * 0.1f, -4.6f + z * 0.1f),
                0.1f, y == 11 ? greenDark : Shade(green, x * 17 + y));
        }
        AddHitBox(world, new Vector3(8.55f, 0.6f, -4.05f), new Vector3(2.1f, 1.3f, 1.2f));
        // Палеты и стеллажи внутри склада (видны через дверь и дыры)
        var wood = new Color(0.62f, 0.45f, 0.28f);
        foreach (var at in new[] { new Vector3(-5.6f, 0f, -3.2f), new Vector3(2.8f, 0f, -5.6f) })
        {
            var root = SubRoot(world, "Pallet");
            for (int i = 0; i < 5; i++)
                for (int x = 0; x < 12; x++)
                    VoxelBlock(root, at + new Vector3(x * 0.1f, 0.16f, i * 0.24f), 0.1f, wood);
            VoxelCrate(root, at + new Vector3(0.55f, 0.52f, 0.48f), 0.6f, wood,
                Color.Lerp(wood, Color.black, 0.25f));
        }
        var shelf = SubRoot(world, "Shelves");
        var steel = new Color(0.35f, 0.42f, 0.55f);
        for (int lvl = 0; lvl < 3; lvl++)
        {
            for (int x = 0; x < 34; x++)
                VoxelBlock(shelf, new Vector3(2.2f + x * 0.1f, 0.45f + lvl * 0.75f, -9.25f),
                    0.1f, steel);
            for (int i = 0; i < 4; i++)
                VoxelCrate(shelf, new Vector3(2.6f + i * 0.85f, 0.78f + lvl * 0.75f, -9.25f),
                    0.55f, wood, Color.Lerp(wood, Color.black, 0.25f));
        }
    }

    // Трава пучками у здания и по газону, как на референсе.
    void BuildGrass(Transform world)
    {
        var greens = new[]
        {
            new Color(0.38f, 0.62f, 0.24f), new Color(0.46f, 0.70f, 0.28f),
            new Color(0.32f, 0.55f, 0.22f), new Color(0.55f, 0.74f, 0.32f),
        };
        var rng = new System.Random(2026);
        for (int i = 0; i < 950; i++)
        {
            float x, z;
            if (i < 600) { x = -7.4f + (float)rng.NextDouble() * 14.8f; z = -7.35f + (float)rng.NextDouble() * 1.1f; }
            else { x = -8f + (float)rng.NextDouble() * 16f; z = -6.2f + (float)rng.NextDouble() * 8.6f; }
            float h = 0.11f + (float)rng.NextDouble() * 0.20f;
            var blade = Cube(new Vector3(x, h / 2f, z),
                new Vector3(0.055f, h, 0.055f), greens[rng.Next(greens.Length)], world,
                castShadow: false, receiveShadow: false);
            blade.transform.localRotation = Quaternion.Euler(
                (float)(rng.NextDouble() * 24 - 12), rng.Next(360),
                (float)(rng.NextDouble() * 24 - 12));
        }
    }

    void BuildTrees(Transform world)
    {
        var spots = new[]
        {
            new Vector3(-7.6f, 0f, 0.8f), new Vector3(7.8f, 0f, -0.6f),
            new Vector3(-6.8f, 0f, -5.4f), new Vector3(7.0f, 0f, -5.8f),
        };
        var trunk = new Color(0.42f, 0.30f, 0.18f);
        var leaf = new Color(0.24f, 0.50f, 0.22f);
        var leaf2 = new Color(0.30f, 0.58f, 0.26f);
        var rng = new System.Random(777);
        foreach (var at in spots)
        {
            var tree = SubRoot(world, "Tree");
            for (int y = 0; y < 16; y++)
                VoxelBlock(tree, at + new Vector3(0f, 0.075f + y * 0.15f, 0f), 0.15f, trunk);
            for (int x = -4; x <= 4; x++)
            for (int y = 0; y <= 6; y++)
            for (int z = -4; z <= 4; z++)
            {
                float d = (x * x + z * z) / 16f + Mathf.Pow(y - 3f, 2f) / 12f;
                if (d > 1f || rng.NextDouble() < 0.18) continue;
                VoxelBlock(tree, at + new Vector3(x * 0.22f, 2.5f + y * 0.22f, z * 0.22f),
                    0.22f, rng.NextDouble() < 0.5 ? leaf : leaf2);
            }
        }
    }

    void BuildClouds(Transform world)
    {
        var white = new Color(0.97f, 0.98f, 1f);
        var rng = new System.Random(42);
        for (int i = 0; i < 7; i++)
        {
            var at = new Vector3(rng.Next(-26, 27), rng.Next(13, 20), rng.Next(-34, -12));
            int puffs = rng.Next(3, 6);
            for (int p = 0; p < puffs; p++)
                Cube(at + new Vector3(p * 1.7f - puffs * 0.8f, rng.Next(-1, 2) * 0.4f, 0f),
                    new Vector3(rng.Next(18, 34) / 10f, 0.8f, 1.6f), white, world,
                    castShadow: false, receiveShadow: false);
        }
        // Далёкие дома-силуэты
        var far = new Color(0.78f, 0.83f, 0.90f);
        for (int i = 0; i < 9; i++)
        {
            float h = 6f + (i * 37 % 9);
            Cube(new Vector3(-34f + i * 8.5f, h / 2f, -38f), new Vector3(6f, h, 4f), far, world,
                castShadow: false, receiveShadow: false);
        }
    }

    void BuildBarrel(Transform world, Vector3 at)
    {
        world = SubRoot(world, "Barrel");
        var red = new Color(0.78f, 0.18f, 0.14f);
        var redDark = Color.Lerp(red, Color.black, 0.25f);
        const float s = 0.1f;
        for (int y = 0; y < 9; y++)
        for (int x = -2; x <= 2; x++)
        for (int z = -2; z <= 2; z++)
        {
            if (Mathf.Abs(x) == 2 && Mathf.Abs(z) == 2) continue; // скруглить углы
            bool shell = Mathf.Abs(x) == 2 || Mathf.Abs(z) == 2 || y == 0 || y == 8;
            if (!shell) continue;
            var go = VoxelBlock(world, at + new Vector3(x * s, 0.05f + y * s, z * s), s,
                y == 2 || y == 6 ? redDark : red);
            _barrelVoxels.Add(go.transform);
        }
        AddHitBox(world.parent, at + new Vector3(0f, 0.45f, 0f), new Vector3(0.55f, 0.95f, 0.55f));
    }

    void BuildLamp(Transform world, Vector3 at)
    {
        world = SubRoot(world, "Lamp");
        var pole = new Color(0.25f, 0.27f, 0.30f);
        for (int y = 0; y < 30; y++)
            VoxelBlock(world, at + new Vector3(0f, 0.05f + y * 0.1f, 0f), 0.1f, pole);
        var armDir = at.x < 0 ? 1f : -1f;
        for (int i = 1; i <= 6; i++)
            VoxelBlock(world, at + new Vector3(armDir * i * 0.1f, 3.05f, 0f), 0.1f, pole);
        VoxelBlock(world, at + new Vector3(armDir * 0.65f, 2.95f, 0f), 0.16f,
            new Color(1f, 0.92f, 0.65f));
    }

    void VoxelCrate(Transform parent, Vector3 center, float size, Color wood, Color frame)
    {
        const float s = 0.1f;
        int n = Mathf.RoundToInt(size / s);
        for (int x = 0; x < n; x++)
        for (int y = 0; y < n; y++)
        for (int z = 0; z < n; z++)
        {
            bool shell = x == 0 || x == n - 1 || y == 0 || y == n - 1 || z == 0 || z == n - 1;
            if (!shell) continue;
            bool edge = (x == 0 || x == n - 1 ? 1 : 0) + (y == 0 || y == n - 1 ? 1 : 0)
                      + (z == 0 || z == n - 1 ? 1 : 0) >= 2;
            VoxelBlock(parent, center + new Vector3(
                    (x - (n - 1) / 2f) * s, (y - (n - 1) / 2f) * s, (z - (n - 1) / 2f) * s),
                s, edge ? frame : wood);
        }
    }

    void AddHitBox(Transform parent, Vector3 pos, Vector3 size)
    {
        var go = new GameObject("hitbox");
        go.layer = 6; // только рейкасты, с телами не сталкивается
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        var col = go.AddComponent<BoxCollider>();
        col.size = size;
        _hitBoxes.Add(col);
    }

    // ---------- Люди ----------
    readonly List<float> _humanPhase = new List<float>();

    void SpawnHumans()
    {
        foreach (var h in _humans) if (h) Destroy(h);
        _humans.Clear();
        _humanPhase.Clear();
        var shirts = new[]
        {
            new Color(0.85f, 0.25f, 0.22f), new Color(0.20f, 0.55f, 0.85f),
            new Color(0.25f, 0.70f, 0.35f), new Color(0.95f, 0.75f, 0.20f),
            new Color(0.60f, 0.30f, 0.85f), new Color(0.95f, 0.50f, 0.15f),
            new Color(0.20f, 0.80f, 0.80f), new Color(0.90f, 0.40f, 0.65f),
            new Color(0.92f, 0.92f, 0.92f),
        };
        var pants = new[]
        {
            new Color(0.16f, 0.22f, 0.45f), new Color(0.25f, 0.25f, 0.28f),
            new Color(0.45f, 0.32f, 0.18f), new Color(0.20f, 0.35f, 0.25f),
            new Color(0.15f, 0.15f, 0.20f), new Color(0.35f, 0.25f, 0.45f),
            new Color(0.50f, 0.20f, 0.20f), new Color(0.25f, 0.40f, 0.55f),
            new Color(0.30f, 0.30f, 0.35f),
        };
        var hairs = new[]
        {
            new Color(0.25f, 0.16f, 0.10f), new Color(0.08f, 0.08f, 0.08f),
            new Color(0.75f, 0.60f, 0.25f), new Color(0.45f, 0.25f, 0.12f),
            new Color(0.10f, 0.10f, 0.12f), new Color(0.65f, 0.40f, 0.20f),
            new Color(0.85f, 0.70f, 0.40f), new Color(0.30f, 0.18f, 0.10f),
            new Color(0.55f, 0.55f, 0.58f),
        };
        var skins = new[]
        {
            new Color(0.96f, 0.76f, 0.60f), new Color(0.88f, 0.64f, 0.46f),
            new Color(0.72f, 0.50f, 0.34f), new Color(0.55f, 0.38f, 0.26f),
        };
        int n = 0;
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 3; col++, n++)
        {
            var at = new Vector3((col - 1) * 1.9f + (row - 1) * 0.25f, 0f, -row * 1.9f + 0.4f);
            var human = BuildHuman(at, shirts[n], pants[n], hairs[n], skins[n % skins.Length], n);
            human.transform.rotation = Quaternion.Euler(0f, (n * 37 % 25) - 12f, 0f);
            _humans.Add(human);
            _humanPhase.Add(n * 1.37f);
        }
    }

    // Человечек ~1,8 м из вокселей 0,05 м: лицо, одежда, у каждого своя фишка —
    // кепка, очки, борода, юбка, длинные волосы, галстук.
    GameObject BuildHuman(Vector3 at, Color shirt, Color pants, Color hair, Color skin, int variant)
    {
        var root = new GameObject("VoxelHuman");
        root.transform.position = at;
        var skinDark = Color.Lerp(skin, Color.black, 0.14f);
        const float v = Vox;
        bool skirt = variant == 7;
        bool longHair = variant == 2 || variant == 7;
        bool cap = variant == 0 || variant == 5;
        bool glasses = variant == 1 || variant == 8;
        bool beard = variant == 3;
        bool tie = variant == 4;

        var cells = new Dictionary<Vector3Int, Color>();
        void Box(int x0, int x1, int y0, int y1, int z0, int z1, Color c)
        {
            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            for (int z = z0; z <= z1; z++)
                cells[new Vector3Int(x, y, z)] = c;
        }
        void Put(int x, int y, int z, Color c) => Box(x, x, y, y, z, z, c);

        // Ноги, ботинки, отвороты / юбка
        if (skirt)
        {
            Box(-5, -2, 0, 9, -2, 1, skin);
            Box(2, 5, 0, 9, -2, 1, skin);
            Box(-6, 6, 10, 15, -3, 3, Color.Lerp(shirt, Color.black, 0.12f));
            Box(-5, 5, 14, 15, -2, 2, shirt);
        }
        else
        {
            Box(-5, -2, 0, 15, -2, 1, pants);
            Box(2, 5, 0, 15, -2, 1, pants);
            Box(-5, -2, 2, 2, -2, 1, Color.Lerp(pants, Color.white, 0.25f));
            Box(2, 5, 2, 2, -2, 1, Color.Lerp(pants, Color.white, 0.25f));
        }
        var shoe = variant % 3 == 0 ? new Color(0.85f, 0.85f, 0.88f) : Color.black;
        Box(-5, -2, 0, 1, 2, 3, shoe);
        Box(2, 5, 0, 1, 2, 3, shoe);
        // Торс
        Box(-5, 5, 16, 27, -2, 2, shirt);
        if (!skirt)
        {
            Box(-5, 5, 16, 16, -2, 2, new Color(0.20f, 0.14f, 0.10f));
            Put(0, 16, 2, new Color(0.85f, 0.70f, 0.25f)); // пряжка
        }
        if (tie)
        {
            for (int y = 19; y <= 26; y++) Put(0, y, 2, new Color(0.70f, 0.12f, 0.18f));
            Box(-1, 1, 27, 27, 2, 2, Color.white);
        }
        else
        {
            for (int y = 18; y <= 26; y += 2) Put(0, y, 2, Color.Lerp(shirt, Color.black, 0.45f));
            Box(2, 4, 23, 25, 2, 2, Color.Lerp(shirt, Color.black, 0.18f)); // карман
        }
        Box(-5, 5, 27, 27, -2, 2, Color.Lerp(shirt, Color.black, 0.15f)); // воротник
        // Руки чуть согнуты: плечо у тела, кисть вынесена вперёд
        Box(-8, -7, 22, 27, -1, 1, shirt);
        Box(7, 8, 22, 27, -1, 1, shirt);
        Box(-8, -7, 17, 21, 0, 2, skin);
        Box(7, 8, 17, 21, 0, 2, skin);
        Box(-8, -7, 15, 16, 1, 3, skinDark);
        Box(7, 8, 15, 16, 1, 3, skinDark);
        // Шея и голова
        Box(-1, 1, 28, 28, -1, 1, skin);
        Box(-3, 3, 29, 35, -3, 3, skin);
        Box(-3, 3, 34, 35, -3, 3, hair);
        Box(-3, 3, longHair ? 22 : 30, 35, -3, -3, hair);
        Box(-3, -3, longHair ? 24 : 32, 35, -2, 2, hair);
        Box(3, 3, longHair ? 24 : 32, 35, -2, 2, hair);
        Put(-4, 31, 0, skin); Put(4, 31, 0, skin); // уши
        if (cap)
        {
            var capColor = Color.Lerp(shirt, Color.black, 0.3f);
            Box(-3, 3, 35, 36, -3, 3, capColor);
            Box(-2, 2, 34, 34, 4, 6, capColor); // козырёк
        }
        // Лицо
        Put(-2, 33, 3, hair); Put(-1, 33, 3, hair);
        Put(1, 33, 3, hair); Put(2, 33, 3, hair);
        Put(-2, 32, 3, Color.black); Put(2, 32, 3, Color.black);
        if (glasses)
        {
            Box(-3, -1, 32, 32, 3, 3, Color.black);
            Box(1, 3, 32, 32, 3, 3, Color.black);
            Put(0, 32, 3, Color.black);
            Put(-2, 32, 3, new Color(0.65f, 0.85f, 0.95f));
            Put(2, 32, 3, new Color(0.65f, 0.85f, 0.95f));
        }
        Put(0, 31, 4, skinDark); // нос
        if (beard)
        {
            Box(-3, 3, 28, 30, 2, 3, hair);
            Box(-3, -3, 29, 31, 0, 2, hair);
            Box(3, 3, 29, 31, 0, 2, hair);
            Box(-1, 1, 30, 30, 3, 3, new Color(0.55f, 0.25f, 0.22f));
        }
        else
        {
            Box(-1, 1, 30, 30, 3, 3, new Color(0.55f, 0.25f, 0.22f)); // рот
            Put(-3, 31, 3, Color.Lerp(skin, new Color(0.95f, 0.5f, 0.45f), 0.55f));
            Put(3, 31, 3, Color.Lerp(skin, new Color(0.95f, 0.5f, 0.45f), 0.55f));
        }

        var dirs = new[]
        {
            Vector3Int.right, Vector3Int.left, Vector3Int.up,
            Vector3Int.down, new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1),
        };
        foreach (var kv in cells)
        {
            bool surface = false;
            foreach (var d in dirs)
                if (!cells.ContainsKey(kv.Key + d)) { surface = true; break; }
            if (!surface) continue;
            VoxelBlock(root.transform,
                new Vector3(kv.Key.x * v, kv.Key.y * v + v / 2f, kv.Key.z * v), v, kv.Value);
        }

        AddHitBox(root.transform, new Vector3(0f, 0.9f, 0f), new Vector3(0.9f, 1.85f, 0.45f));
        return root;
    }

    // ---------- Молоток ----------
    void BuildHammer()
    {
        if (_hammer) Destroy(_hammer.gameObject);
        _hammer = new GameObject("Hammer").transform;
        _hammer.SetParent(_cam.transform, false);
        var skin = new Color(0.96f, 0.76f, 0.60f);
        var sleeve = new Color(0.20f, 0.45f, 0.75f);
        var wood = new Color(0.55f, 0.38f, 0.22f);
        var woodDark = Color.Lerp(wood, Color.black, 0.25f);
        var steel = new Color(0.58f, 0.61f, 0.65f);
        var steelDark = new Color(0.36f, 0.38f, 0.42f);

        var arm = Cube(new Vector3(0.12f, -0.20f, -0.16f), new Vector3(0.105f, 0.105f, 0.46f), sleeve, _hammer);
        arm.transform.localRotation = Quaternion.Euler(20f, -16f, 0f);
        var cuff = Cube(new Vector3(0.045f, -0.075f, -0.045f), new Vector3(0.115f, 0.115f, 0.09f),
            Color.Lerp(sleeve, Color.white, 0.35f), _hammer);
        cuff.transform.localRotation = Quaternion.Euler(20f, -16f, 0f);
        // Кисть: ладонь и пальцы вокруг рукоятки
        Cube(new Vector3(0f, -0.01f, -0.015f), new Vector3(0.085f, 0.11f, 0.085f), skin, _hammer);
        for (int i = 0; i < 4; i++)
            Cube(new Vector3(0.028f, -0.045f + i * 0.028f, 0.035f),
                new Vector3(0.055f, 0.024f, 0.045f), Color.Lerp(skin, Color.black, 0.08f), _hammer);
        Cube(new Vector3(-0.045f, 0.035f, 0.03f), new Vector3(0.03f, 0.07f, 0.035f), skin, _hammer);
        // Рукоятка с обмоткой
        var handle = Cube(new Vector3(0f, 0.15f, 0.03f), new Vector3(0.042f, 0.40f, 0.042f), wood, _hammer);
        handle.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        for (int i = 0; i < 3; i++)
        {
            var wrap = Cube(new Vector3(0.004f * i, 0.02f + i * 0.05f, 0.032f),
                new Vector3(0.05f, 0.018f, 0.05f), woodDark, _hammer);
            wrap.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        }
        // Головка: боёк, носок-гвоздодёр
        var head = Cube(new Vector3(0.012f, 0.36f, 0.07f), new Vector3(0.06f, 0.08f, 0.17f), steel, _hammer);
        head.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        var face = Cube(new Vector3(0.012f, 0.36f, 0.175f), new Vector3(0.082f, 0.098f, 0.032f), steelDark, _hammer);
        face.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        var claw = Cube(new Vector3(0.012f, 0.39f, -0.055f), new Vector3(0.045f, 0.045f, 0.10f), steelDark, _hammer);
        claw.transform.localRotation = Quaternion.Euler(28f, 0f, 4f);

        _hammer.localPosition = new Vector3(0.37f, -0.40f, 0.74f);
        _hammer.localScale = Vector3.one * 0.72f;
        _hammer.localRotation = Quaternion.Euler(6f, -10f, 0f);
    }

    void AnimateHammer(float dt, bool moving)
    {
        if (_swingT < 1f) _swingT = Mathf.Min(1f, _swingT + dt / 0.28f);
        if (!_swingHitDone && _swingT >= 0.45f)
        {
            _swingHitDone = true;
            if (!_shotMode) HammerHit();
        }
        float t = _swingT;
        float swing = t < 0.35f ? -Mathf.Sin(t / 0.35f * Mathf.PI * 0.5f) * 0.55f
                    : t < 0.55f ? Mathf.Lerp(-0.55f, 1f, (t - 0.35f) / 0.20f)
                    : Mathf.Lerp(1f, 0f, (t - 0.55f) / 0.45f);
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.012f : Mathf.Sin(Time.time * 1.6f) * 0.004f;
        float swayX = _locked ? Mathf.Clamp(-Input.GetAxis("Mouse X") * 0.012f, -0.03f, 0.03f) : 0f;
        _hammer.localPosition = new Vector3(0.37f + swayX, -0.40f + bob - swing * 0.05f,
            0.74f + swing * 0.15f);
        _hammer.localRotation = Quaternion.Euler(6f + swing * 64f, -10f - swing * 8f, swing * 10f);
    }

    // ---------- Дробовик ----------
    void BuildWeapons()
    {
        BuildHammer();
        BuildShotgun();
        BuildBombTool();
        foreach (var r in _cam.GetComponentsInChildren<MeshRenderer>(true))
        {
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }
        Equip(_weapon);
    }

    void Equip(int weapon)
    {
        _weapon = weapon;
        if (_hammer) _hammer.gameObject.SetActive(weapon == 1);
        if (_shotgun) _shotgun.gameObject.SetActive(weapon == 2);
        if (_bombTool) _bombTool.gameObject.SetActive(weapon == 3);
    }

    void BuildShotgun()
    {
        if (_shotgun) Destroy(_shotgun.gameObject);
        _shotgun = new GameObject("Shotgun").transform;
        _shotgun.SetParent(_cam.transform, false);
        var skin = new Color(0.96f, 0.76f, 0.60f);
        var sleeve = new Color(0.20f, 0.45f, 0.75f);
        var wood = new Color(0.50f, 0.32f, 0.18f);
        var woodDark = Color.Lerp(wood, Color.black, 0.3f);
        var steel = new Color(0.10f, 0.11f, 0.13f);
        var steelLight = new Color(0.22f, 0.24f, 0.28f);

        // Приклад и цевьё
        var stock = Cube(new Vector3(0f, -0.075f, -0.30f), new Vector3(0.055f, 0.14f, 0.36f), wood, _shotgun);
        stock.transform.localRotation = Quaternion.Euler(14f, 0f, 0f);
        Cube(new Vector3(0f, -0.045f, -0.13f), new Vector3(0.05f, 0.10f, 0.10f), woodDark, _shotgun);
        // Ствольная коробка, ствол, магазинная трубка
        Cube(new Vector3(0f, 0f, 0.04f), new Vector3(0.062f, 0.095f, 0.32f), steel, _shotgun);
        Cube(new Vector3(0f, 0.038f, 0.42f), new Vector3(0.046f, 0.046f, 0.56f), steel, _shotgun);
        Cube(new Vector3(0f, 0.038f, 0.71f), new Vector3(0.056f, 0.056f, 0.05f), steelLight, _shotgun);
        Cube(new Vector3(0f, -0.018f, 0.40f), new Vector3(0.036f, 0.036f, 0.52f), steelLight, _shotgun);
        Cube(new Vector3(0f, 0.078f, 0.66f), new Vector3(0.012f, 0.032f, 0.012f), steelLight, _shotgun);
        Cube(new Vector3(0f, -0.062f, -0.02f), new Vector3(0.02f, 0.035f, 0.09f), steel, _shotgun);
        // Помпа (двигается при перезарядке)
        _pump = new GameObject("Pump").transform;
        _pump.SetParent(_shotgun, false);
        _pump.localPosition = new Vector3(0f, -0.018f, 0.34f);
        Cube(Vector3.zero, new Vector3(0.062f, 0.062f, 0.22f), wood, _pump);
        for (int i = 0; i < 4; i++)
            Cube(new Vector3(0f, 0f, -0.075f + i * 0.05f),
                new Vector3(0.066f, 0.066f, 0.016f), woodDark, _pump);
        // Руки: левая на помпе, правая на рукоятке, рукава уходят вниз экрана
        Cube(new Vector3(0f, -0.085f, 0.34f), new Vector3(0.075f, 0.055f, 0.12f), skin, _shotgun);
        Cube(new Vector3(0.01f, -0.095f, -0.12f), new Vector3(0.075f, 0.09f, 0.08f), skin, _shotgun);
        var armL = Cube(new Vector3(0.10f, -0.26f, 0.16f), new Vector3(0.10f, 0.10f, 0.52f), sleeve, _shotgun);
        armL.transform.localRotation = Quaternion.Euler(38f, -18f, 0f);
        var armR = Cube(new Vector3(0.13f, -0.28f, -0.28f), new Vector3(0.10f, 0.10f, 0.44f), sleeve, _shotgun);
        armR.transform.localRotation = Quaternion.Euler(42f, -22f, 0f);

        _shotgun.localPosition = new Vector3(0.35f, -0.35f, 0.50f);
        _shotgun.localScale = Vector3.one * 0.88f;
        _shotgun.localRotation = Quaternion.Euler(2f, -9f, 0f);
    }

    float _sinceShot = 10f;

    void AnimateShotgun(float dt, bool moving)
    {
        _sinceShot += dt;
        _recoil = Mathf.Max(0f, _recoil - dt * 3.0f);
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.010f : Mathf.Sin(Time.time * 1.6f) * 0.003f;
        float swayX = _locked ? Mathf.Clamp(-Input.GetAxis("Mouse X") * 0.010f, -0.025f, 0.025f) : 0f;
        _shotgun.localPosition = new Vector3(0.35f + swayX,
            -0.35f + bob + _recoil * 0.035f, 0.50f - _recoil * 0.15f);
        _shotgun.localRotation = Quaternion.Euler(2f - _recoil * 13f, -9f, _recoil * 3f);
        // Помпа: назад-вперёд после выстрела
        float pump = _sinceShot > 0.28f && _sinceShot < 0.62f
            ? Mathf.Sin((_sinceShot - 0.28f) / 0.34f * Mathf.PI) : 0f;
        if (_pump) _pump.localPosition = new Vector3(0f, -0.018f, 0.34f - pump * 0.10f);
    }


    // Бомба в руке (инструмент 3): красная шашка с фитилём, ЛКМ — бросить,
    // взрывается через 2,2 с с писком, как заряды в Teardown.
    void BuildBombTool()
    {
        if (_bombTool) Destroy(_bombTool.gameObject);
        _bombTool = new GameObject("BombTool").transform;
        _bombTool.SetParent(_cam.transform, false);
        var skin = new Color(0.96f, 0.76f, 0.60f);
        var sleeve = new Color(0.20f, 0.45f, 0.75f);
        var red = new Color(0.82f, 0.16f, 0.12f);
        var redDark = Color.Lerp(red, Color.black, 0.3f);
        for (int i = 0; i < 3; i++)
        {
            var stick = Cube(new Vector3((i - 1) * 0.055f, 0.10f, 0.02f),
                new Vector3(0.05f, 0.30f, 0.05f), i == 1 ? redDark : red, _bombTool);
            stick.transform.localRotation = Quaternion.Euler(-14f, 0f, (i - 1) * 7f);
        }
        Cube(new Vector3(0f, 0.08f, 0.02f), new Vector3(0.19f, 0.07f, 0.09f),
            new Color(0.15f, 0.15f, 0.17f), _bombTool);
        Cube(new Vector3(0f, 0.29f, -0.015f), new Vector3(0.035f, 0.10f, 0.035f),
            new Color(0.92f, 0.85f, 0.55f), _bombTool);
        Cube(new Vector3(0f, -0.02f, 0f), new Vector3(0.10f, 0.12f, 0.10f), skin, _bombTool);
        var arm = Cube(new Vector3(0.13f, -0.22f, -0.18f),
            new Vector3(0.105f, 0.105f, 0.46f), sleeve, _bombTool);
        arm.transform.localRotation = Quaternion.Euler(24f, -18f, 0f);
        _bombTool.localPosition = new Vector3(0.34f, -0.42f, 0.70f);
        _bombTool.localScale = Vector3.one * 0.62f;
        _bombTool.localRotation = Quaternion.Euler(8f, -12f, 0f);
    }

    void AnimateBombTool(float dt, bool moving)
    {
        if (_bombThrowT < 1f) _bombThrowT = Mathf.Min(1f, _bombThrowT + dt / 0.45f);
        float t = _bombThrowT;
        float swing = t < 0.4f ? Mathf.Sin(t / 0.4f * Mathf.PI * 0.5f)
                    : 1f - (t - 0.4f) / 0.6f;
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.012f
                    : Mathf.Sin(Time.time * 1.6f) * 0.004f;
        _bombTool.localPosition = new Vector3(0.34f, -0.42f + bob + swing * 0.10f,
            0.70f + swing * 0.22f);
        _bombTool.localRotation = Quaternion.Euler(8f + swing * 55f, -12f, 0f);
    }

    void ThrowBomb()
    {
        if (_bombs <= 0)
        {
            _message = "Бомбы закончились";
            _messageUntil = Time.time + 2.5f;
            Play(_sndPop, 0.3f, 0.7f);
            return;
        }
        _bombs--;
        _bombThrowT = 0f;
        var bomb = new GameObject("Bomb");
        bomb.transform.position = _cam.transform.TransformPoint(0.25f, -0.2f, 0.8f);
        var red = new Color(0.82f, 0.16f, 0.12f);
        for (int i = 0; i < 3; i++)
            Cube(new Vector3((i - 1) * 0.06f, 0f, 0f), new Vector3(0.055f, 0.32f, 0.055f),
                red, bomb.transform);
        Cube(Vector3.zero, new Vector3(0.20f, 0.08f, 0.10f),
            new Color(0.15f, 0.15f, 0.17f), bomb.transform);
        var light = Cube(Vector3.up * 0.20f, Vector3.one * 0.05f,
            new Color(1f, 0.25f, 0.15f), bomb.transform,
            castShadow: false, receiveShadow: false);
        bomb.AddComponent<BoxCollider>().size = new Vector3(0.22f, 0.34f, 0.12f);
        var rb = bomb.AddComponent<Rigidbody>();
        rb.mass = 0.8f;
        rb.velocity = _cam.transform.forward * 9f + Vector3.up * 2.2f;
        rb.angularVelocity = Random.insideUnitSphere * 6f;
        StartCoroutine(BombFuse(bomb, light));
    }

    IEnumerator BombFuse(GameObject bomb, GameObject light)
    {
        float t = 0f;
        while (t < 2.2f)
        {
            if (bomb == null) yield break;
            bool on = (t * (t > 1.5f ? 7f : 3f)) % 1f < 0.5f;
            if (light) light.SetActive(on);
            if (on) Play(_sndBeep, 0.35f);
            yield return new WaitForSeconds(0.14f);
            t += 0.14f;
        }
        if (bomb == null) yield break;
        Vector3 at = bomb.transform.position;
        Destroy(bomb);
        ExplodeAt(at, 3.1f, 15f);
    }

    HashSet<Transform> InactiveRoots()
    {
        HashSet<Transform> set = null;
        foreach (var h in _humans)
            if (h && !h.activeInHierarchy)
                (set ??= new HashSet<Transform>()).Add(h.transform);
        return set;
    }

    // Цель вдоль луча прицела: целые воксели, воксели упавших кусков и
    // обломки из кучи — бить и стрелять можно по всему разрушаемому.
    Transform FindVoxelAlongRay(Vector3 origin, Vector3 dir, float range, out float bestT)
    {
        Transform best = null;
        float bestDist = float.MaxValue;
        var inactive = InactiveRoots();
        void Consider(Transform tr)
        {
            if (tr == null) return;
            Vector3 to = tr.position - origin;
            float t = Vector3.Dot(to, dir);
            if (t < 0.15f || t > range || t >= bestDist) return;
            float perp = (to - dir * t).magnitude;
            float tol = Mathf.Max(0.065f, tr.lossyScale.x * 0.8f);
            if (perp > tol) return;
            best = tr;
            bestDist = t;
        }
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            if (inactive != null && _voxelRoot.TryGetValue(tr, out var root)
                && inactive.Contains(root)) continue;
            Consider(tr);
        }
        foreach (var c in _chunks)
        {
            if (!c) continue;
            var body = c.GetComponent<ChunkBody>();
            if (body == null || body.Broken) continue;
            // Быстрая отсечка по сфере куска, чтобы не перебирать все воксели.
            Vector3 to = c.transform.position - origin;
            float t = Vector3.Dot(to, dir);
            if (t < -body.Radius || t > range + body.Radius) continue;
            if ((to - dir * Mathf.Max(t, 0f)).magnitude > body.Radius + 0.1f) continue;
            foreach (var tr in body.Voxels) Consider(tr);
        }
        foreach (var d in _debris)
            if (d) Consider(d.transform);
        bestT = bestDist;
        return best;
    }

    // Выстрел дробью: 9 дробин с разбросом, каждая выбивает кусок стены/тела.
    void FireShotgun()
    {
        if (_shotCooldown > 0f) return;
        if (_shells <= 0)
        {
            _message = "Патроны закончились";
            _messageUntil = Time.time + 2.5f;
            Play(_sndPop, 0.3f, 0.7f);
            _shotCooldown = 0.4f;
            return;
        }
        _shells--;
        _shotCooldown = 0.85f;
        _sinceShot = 0f;
        _recoil = 1f;
        _kick = Mathf.Max(_kick, 1.5f);
        Play(_sndShot, 1f);
        Vector3 origin = _cam.transform.position;
        _flash.transform.position = _cam.transform.TransformPoint(0.28f, -0.22f, 1.35f);
        _flash.intensity = 5f;
        Dust(_cam.transform.TransformPoint(0.28f, -0.22f, 1.45f),
            new Color(0.75f, 0.74f, 0.72f), 8);
        for (int i = 0; i < 9; i++)
        {
            var local = new Vector3(Random.Range(-0.075f, 0.075f),
                Random.Range(-0.075f, 0.075f), 1f).normalized;
            Vector3 dir = _cam.transform.TransformDirection(local);
            var best = FindVoxelAlongRay(origin, dir, 40f, out _);
            if (best != null)
            {
                var color = best.GetComponent<MeshRenderer>().sharedMaterial.color;
                Chip(best.position, 0.19f);
                Dust(best.position, color, 5);
            }
            else if (Physics.Raycast(origin, dir, out var hit, 40f))
            {
                Dust(hit.point, new Color(0.7f, 0.68f, 0.62f), 3);
            }
        }
    }

    // Удар: цель по самим вокселям вдоль луча прицела (надёжно, как в v0.4),
    // включая упавшие куски и обломки.
    void HammerHit()
    {
        Vector3 origin = _cam.transform.position;
        Vector3 dir = _cam.transform.forward;
        var best = FindVoxelAlongRay(origin, dir, HammerReach, out float bestT);
        if (best != null)
        {
            // Блокирует только не-разрушаемое (земля, крыша): коллайдеры
            // кусков, обломков и хитбоксов удар не останавливают.
            if (Physics.Raycast(origin, dir, out var block, bestT - 0.12f)
                && block.collider.gameObject.name != "hitbox"
                && block.collider.GetComponentInParent<ChunkBody>() == null
                && !_debris.Contains(block.collider.gameObject))
            {
                Play(_sndThud, 0.25f, 0.8f);
                return;
            }
            var color = best.GetComponent<MeshRenderer>().sharedMaterial.color;
            Chip(best.position, ChipRadius);
            Dust(best.position, color, 12);
            Play(_sndCrack, 0.7f);
            Play(_sndThud, 0.5f);
            _kick = 0.55f;
            return;
        }
        if (Physics.Raycast(origin, dir, out var hit, HammerReach)
            && hit.collider.gameObject.name == "hitbox")
        {
            Chip(hit.point, ChipRadius);
            Dust(hit.point, Color.gray, 10);
            Play(_sndCrack, 0.7f);
            _kick = 0.55f;
            return;
        }
        Play(_sndPop, 0.12f, 0.6f); // свист мимо
    }

    // Пыль и мелкие крошки в точке удара: лёгкие частицы без физики.
    void Dust(Vector3 at, Color color, int count)
    {
        for (int i = 0; i < count; i++)
            SpawnParticle(at, Random.Range(0.015f, 0.045f),
                Color.Lerp(color, Color.white, Random.Range(0f, 0.35f)),
                Random.insideUnitSphere * 1.6f + Vector3.up * 1.2f,
                Random.Range(0.5f, 0.9f), 0.6f);
    }

    void SpawnParticle(Vector3 at, float size, Color color, Vector3 vel,
        float life, float gravity)
    {
        if (_particles.Count > 350) return;
        var go = Cube(at, Vector3.one * size, color, null,
            castShadow: false, receiveShadow: false);
        _particles.Add(new Particle
        {
            Go = go, Vel = vel, Scale = Vector3.one * size,
            Age = 0f, Life = life, Gravity = gravity,
        });
    }

    void UpdateParticles(float dt)
    {
        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var pt = _particles[i];
            pt.Age += dt;
            if (pt.Age >= pt.Life || pt.Go == null)
            {
                if (pt.Go) Destroy(pt.Go);
                _particles.RemoveAt(i);
                continue;
            }
            pt.Vel.y -= 9.8f * pt.Gravity * dt;
            pt.Go.transform.position += pt.Vel * dt;
            float k = pt.Age > pt.Life * 0.7f
                ? 1f - (pt.Age - pt.Life * 0.7f) / (pt.Life * 0.3f) : 1f;
            pt.Go.transform.localScale = pt.Scale * Mathf.Max(0.01f, k);
        }
    }

    // Удар по точке: целые воксели, упавшие куски и обломки — всё ломается.
    // Порядок важен: сначала обломки, потом куски и целые, чтобы новые
    // обломки от этого же удара не раскрошились повторно.
    public void Chip(Vector3 point, float radius)
    {
        int n = DamageDebris(point, radius, 0.7f, false);
        n += DamageChunks(point, radius, 0.7f, false);
        n += Detach(point, radius, 0.7f);
        if (n > 0) { QueueCollapse(); return; }
        // Прицел между вокселями: ломаем ближайший разрушаемый в радиусе.
        Transform nearest = null;
        float nd = radius + 0.35f;
        void Consider(Transform tr)
        {
            if (tr == null) return;
            float d = Vector3.Distance(tr.position, point);
            if (d < nd) { nd = d; nearest = tr; }
        }
        var inactive = InactiveRoots();
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            if (inactive != null && _voxelRoot.TryGetValue(tr, out var root)
                && inactive.Contains(root)) continue;
            Consider(tr);
        }
        foreach (var c in _chunks)
        {
            if (!c) continue;
            var body = c.GetComponent<ChunkBody>();
            if (body == null || body.Broken) continue;
            if (Vector3.Distance(c.transform.position, point) > nd + body.Radius) continue;
            foreach (var tr in body.Voxels) Consider(tr);
        }
        foreach (var d in _debris) if (d) Consider(d.transform);
        if (nearest != null)
        {
            Vector3 at = nearest.position;
            DamageDebris(at, 0.01f, 0.7f, false);
            DamageChunks(at, 0.01f, 0.7f, false);
            Detach(at, 0.01f, 0.7f);
            QueueCollapse();
        }
    }

    public void ExplodeAt(Vector3 center, float radius, float force)
    {
        DamageDebris(center, radius, force, true);
        DamageChunks(center, radius, force, true);
        Detach(center, radius, force);
        _flash.transform.position = center + Vector3.up * 0.4f;
        _flash.intensity = 6f;
        Play(_sndBoom, 1f);
        _kick = Mathf.Max(_kick, 1.4f);
        // Дым и искры — частицы без физики
        for (int i = 0; i < 22; i++)
        {
            var c = i < 7 ? new Color(1f, 0.62f, 0.25f) : new Color(0.32f, 0.31f, 0.30f);
            SpawnParticle(center + Random.insideUnitSphere * 0.5f,
                Random.Range(0.08f, 0.22f), c,
                Random.insideUnitSphere * 3.2f + Vector3.up * 2.6f,
                Random.Range(0.7f, 1.5f), i < 7 ? 1f : 0.15f);
        }
        QueueCollapse();
    }

    static bool InRagged(Vector3 p, Vector3 center, float radius)
    {
        Vector3 dir = p - center;
        float ragged = radius * (0.70f + 0.58f * RaggedNoise(dir, center)
            + 0.16f * Mathf.Sin(p.x * 6.3f + p.y * 8.1f + p.z * 4.7f));
        return dir.sqrMagnitude <= ragged * ragged;
    }

    // Урон по упавшим кускам: воксели в радиусе отламываются обломками,
    // остаток куска переформировывается в меньшие куски (лежавший на земле
    // и не потерявший опору остаётся лежать, потерявший — падает).
    int DamageChunks(Vector3 center, float radius, float force, bool explosion)
    {
        int count = 0;
        for (int ci = _chunks.Count - 1; ci >= 0; ci--)
        {
            var go = _chunks[ci];
            if (!go) { _chunks.RemoveAt(ci); continue; }
            var body = go.GetComponent<ChunkBody>();
            if (body == null || body.Broken) continue;
            if (Vector3.Distance(go.transform.position, center) > radius + body.Radius)
                continue;
            var hit = new List<Transform>();
            var rest = new List<Transform>();
            foreach (var tr in body.Voxels)
            {
                if (tr == null) continue;
                if (InRagged(tr.position, center, radius)) hit.Add(tr);
                else rest.Add(tr);
            }
            if (hit.Count == 0) continue;
            count += hit.Count;
            _destroyed += hit.Count;
            var rb = go.GetComponent<Rigidbody>();
            Vector3 vel = rb ? rb.velocity : Vector3.zero;
            Vector3 ang = rb ? rb.angularVelocity : Vector3.zero;
            bool wasSettled = body.Settled;
            float breakSpeed = body.BreakSpeed;
            Quaternion frame = go.transform.rotation;
            var barrelSet = body.BarrelVoxels;
            body.Broken = true;
            foreach (var tr in hit) tr.SetParent(null, true);
            foreach (var tr in rest) tr.SetParent(null, true);
            _chunks.RemoveAt(ci);
            Destroy(go);
            bool barrelHit = false;
            foreach (var tr in hit)
            {
                if (barrelSet != null && barrelSet.Remove(tr)) barrelHit = true;
                MakeDebris(tr, tr.position - center, radius, force, vel);
            }
            if (barrelHit) StartCoroutine(BarrelBoom(center));
            foreach (var group in ClusterByAdjacency(rest, 650))
            {
                if (group.Count <= 2)
                {
                    foreach (var tr in group)
                        MakeDebris(tr, Random.insideUnitSphere * 0.2f, 1f, 0.3f, vel);
                    continue;
                }
                Vector3 gc = CentroidOf(group);
                Vector3 gv = explosion
                    ? vel + (gc - center).normalized * Mathf.Clamp(force * 0.16f, 0f, 2.4f)
                        + Vector3.up * 0.6f
                    : vel * 0.4f;
                Vector3 ga = ang * 0.6f
                    + (explosion ? Random.insideUnitSphere * 0.5f : Vector3.zero);
                bool settled = wasSettled && !explosion && TouchesGround(group);
                var subBarrel = new HashSet<Transform>();
                if (barrelSet != null)
                    foreach (var tr in group)
                        if (barrelSet.Contains(tr)) subBarrel.Add(tr);
                MakeChunk(group, gv, ga, breakSpeed, settled, subBarrel, frame, true);
            }
        }
        return count;
    }

    static bool TouchesGround(List<Transform> group)
    {
        foreach (var tr in group)
            if (tr.position.y - tr.lossyScale.x * 0.5f < 0.09f) return true;
        return false;
    }

    // Урон по куче обломков: удар крошит обломок на мелкие биты, взрыв
    // поднимает обломки в воздух (застывшие снова получают физику).
    int DamageDebris(Vector3 center, float radius, float force, bool explosion)
    {
        int count = 0;
        for (int i = _debris.Count - 1; i >= 0; i--)
        {
            var go = _debris[i];
            if (!go) { _debris.RemoveAt(i); continue; }
            Vector3 p = go.transform.position;
            if (!InRagged(p, center, radius)) continue;
            count++;
            if (explosion)
            {
                var rb = go.GetComponent<Rigidbody>();
                if (rb == null)
                {
                    rb = go.AddComponent<Rigidbody>();
                    float vs = go.transform.localScale.x;
                    rb.mass = Mathf.Max(0.15f, vs * vs * vs * 220f);
                    rb.drag = 0.35f;
                    rb.angularDrag = 0.6f;
                    rb.sleepThreshold = 0.35f;
                }
                rb.isKinematic = false;
                Vector3 dir = p - center;
                float falloff = radius > 0.01f
                    ? 1f - Mathf.Clamp01(dir.magnitude / radius) : 0f;
                rb.velocity += (dir.normalized + Vector3.up * 0.35f)
                    * force * (0.25f + falloff * 0.75f)
                    / (1f + go.transform.localScale.x * 4f);
                rb.angularVelocity += Random.insideUnitSphere * 5f;
                StartCoroutine(SettleDebris(go, rb));
            }
            else
            {
                _destroyed++;
                float size = go.transform.localScale.x;
                var color = go.GetComponent<MeshRenderer>().sharedMaterial.color;
                _debris.RemoveAt(i);
                Destroy(go);
                if (size >= 0.09f)
                    for (int k = 0; k < 3; k++)
                        SpawnDebrisBit(p + Random.insideUnitSphere * size * 0.4f,
                            Random.Range(0.035f, 0.07f),
                            Shade(color, Random.Range(0, 100000)),
                            Random.insideUnitSphere * 1.1f + Vector3.up * 1.4f);
            }
        }
        return count;
    }

    void SpawnDebrisBit(Vector3 at, float size, Color color, Vector3 vel)
    {
        var bit = Cube(at, Vector3.one * size, color, null, castShadow: false);
        bit.AddComponent<BoxCollider>();
        var rb = bit.AddComponent<Rigidbody>();
        rb.mass = 0.2f;
        rb.drag = 0.35f;
        rb.sleepThreshold = 0.35f;
        rb.velocity = vel;
        rb.angularVelocity = Random.insideUnitSphere * 6f;
        _debris.Add(bit);
        TrimDebris();
        StartCoroutine(SettleDebris(bit, rb));
    }

    void TrimDebris()
    {
        while (_debris.Count > DebrisLimit)
        {
            var old = _debris[0];
            _debris.RemoveAt(0);
            if (old) Destroy(old);
        }
    }

    int Detach(Vector3 center, float radius, float force)
    {
        int count = 0;
        var barrelHits = new List<Vector3>();
        var inactive = InactiveRoots();
        for (int i = _voxels.Count - 1; i >= 0; i--)
        {
            var tr = _voxels[i];
            if (tr == null) { _voxels.RemoveAt(i); continue; }
            Vector3 p = tr.position;
            Vector3 dir = p - center;
            if (!InRagged(p, center, radius)) continue;
            if (_voxelRoot.TryGetValue(tr, out var root) && root != null)
            {
                if (inactive != null && inactive.Contains(root)) continue;
                _pendingCollapseRoots.Add(root);
            }
            _voxels.RemoveAt(i);
            count++;
            if (_barrelVoxels.Remove(tr) && barrelHits.Count == 0)
                barrelHits.Add(p);
            MakeDebris(tr, dir, radius, force);
        }
        _destroyed += count;
        foreach (var p in barrelHits)
            StartCoroutine(BarrelBoom(p));
        return count;
    }

    // Плавный шум 0..1 по направлению — края дыры получаются рваными,
    // с торчащими вокселями, а не ровным кругом.
    static float RaggedNoise(Vector3 dir, Vector3 center)
    {
        Vector3 d = dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.up;
        float n = Mathf.Sin(d.x * 9.1f + center.x * 3.7f)
                + Mathf.Sin(d.y * 11.3f + center.y * 2.9f)
                + Mathf.Sin(d.z * 7.7f + d.x * 5.3f)
                + Mathf.Sin((d.x + d.y) * 17.9f);
        return Mathf.Clamp01(0.5f + n * 0.16f);
    }

    IEnumerator BarrelBoom(Vector3 at)
    {
        yield return new WaitForSeconds(0.12f);
        ExplodeAt(at, 2.4f, 12f);
    }

    void MakeDebris(Transform tr, Vector3 dir, float radius, float force,
        Vector3 inheritVelocity = default)
    {
        _voxelRoot.Remove(tr);
        _barrelVoxels.Remove(tr);
        var go = tr.gameObject;
        go.transform.SetParent(null, true);
        var col = go.GetComponent<BoxCollider>();
        if (col == null) col = go.AddComponent<BoxCollider>();
        if (tr.lossyScale.x < 0.12f)
            go.GetComponent<MeshRenderer>().shadowCastingMode =
                UnityEngine.Rendering.ShadowCastingMode.Off;
        var rb = go.AddComponent<Rigidbody>();
        rb.velocity = inheritVelocity;
        float vs = tr.localScale.x;
        rb.mass = Mathf.Max(0.15f, vs * vs * vs * 220f); // стена 0,2 м — тяжёлая
        rb.drag = 0.35f;
        rb.angularDrag = 0.6f;
        rb.sleepThreshold = 0.35f;
        float falloff = radius > 0.01f ? 1f - Mathf.Clamp01(dir.magnitude / radius) : 0f;
        rb.AddForce((dir.normalized + Vector3.up * 0.18f) * force
            * (0.25f + falloff * 0.75f) / (1f + vs * 4f), ForceMode.Impulse);
        rb.AddTorque(Random.insideUnitSphere * 5f, ForceMode.Impulse);
        // Обломки остаются кучей на земле, как на референсе: не исчезают
        // быстро, засыпают и застывают; убираем только самые старые по лимиту.
        _debris.Add(go);
        if (vs >= 0.18f && _debris.Count < DebrisLimit * 3 / 4)
        {
            var debrisColor = go.GetComponent<MeshRenderer>().sharedMaterial.color;
            SpawnDebrisBit(go.transform.position + Random.insideUnitSphere * 0.10f,
                Random.Range(0.07f, 0.11f),
                Shade(debrisColor, Random.Range(0, 100000)),
                rb.velocity * 0.7f + Random.insideUnitSphere * 0.8f);
        }
        TrimDebris();
        StartCoroutine(SettleDebris(go, rb));
    }

    IEnumerator SettleDebris(GameObject go, Rigidbody rb)
    {
        yield return new WaitForSeconds(0.7f);
        float waited = 0f;
        while (go && rb && waited < 7f)
        {
            if (rb.IsSleeping()
                || rb.velocity.sqrMagnitude < 0.06f && rb.angularVelocity.sqrMagnitude < 0.3f)
            {
                Destroy(rb); // куча застыла, тела в физике больше нет
                yield break;
            }
            waited += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }
        if (go && rb) Destroy(rb);
    }

    // ---------- Обрушение: часть без опоры падает ВСЕЙ ЧАСТЬЮ ----------
    // Связная часть вокселей без опоры на землю отделяется и падает одним
    // твёрдым куском (одно тело физики, вращение при падении), а не
    // рассыпается на отдельные кубики. Раскалывается только при жёстком
    // ударе об землю.
    public class ChunkBody : MonoBehaviour
    {
        public VoxelHumanGame Game;
        public List<Transform> Voxels;
        public float BreakSpeed;
        public bool HasBarrel;
        public HashSet<Transform> BarrelVoxels;
        public float Radius;
        public bool Settled;
        public float BornAt;
        public bool Broken;
        void OnCollisionEnter(Collision c)
        {
            if (Game != null) Game.OnChunkImpact(this, c);
        }
    }

    void QueueCollapse()
    {
        if (_collapseQueued || _pendingCollapseRoots.Count == 0) return;
        _collapseQueued = true;
        StartCoroutine(CollapseSoon());
    }

    IEnumerator CollapseSoon()
    {
        yield return new WaitForSeconds(0.08f);
        _collapseQueued = false;
        var roots = new HashSet<Transform>(_pendingCollapseRoots);
        _pendingCollapseRoots.Clear();
        Collapse(roots);
    }

    // Соседство вокселей: касаются или почти касаются друг друга.
    static List<int>[] BuildAdjacency(List<Transform> list)
    {
        const float cell = 0.24f;
        var hash = new Dictionary<Vector3Int, List<int>>();
        for (int i = 0; i < list.Count; i++)
        {
            var key = CellOf(list[i].position, cell);
            if (!hash.TryGetValue(key, out var l)) hash[key] = l = new List<int>();
            l.Add(i);
        }
        var adj = new List<int>[list.Count];
        for (int i = 0; i < list.Count; i++) adj[i] = new List<int>();
        for (int i = 0; i < list.Count; i++)
        {
            var a = list[i];
            var key = CellOf(a.position, cell);
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!hash.TryGetValue(key + new Vector3Int(dx, dy, dz), out var l)) continue;
                foreach (int j in l)
                {
                    if (j <= i) continue;
                    var b = list[j];
                    float reach = (a.localScale.x + b.localScale.x) * 0.5f + 0.035f;
                    if ((a.position - b.position).sqrMagnitude <= reach * reach)
                    {
                        adj[i].Add(j);
                        adj[j].Add(i);
                    }
                }
            }
        }
        return adj;
    }

    // Обрушение считается только по затронутым структурам (человек, стена,
    // здание...), а не по всем вокселям мира на каждый удар — это был лаг.
    void Collapse(HashSet<Transform> roots)
    {
        _voxels.RemoveAll(t => t == null);
        var subset = new List<Transform>();
        foreach (var tr in _voxels)
            if (_voxelRoot.TryGetValue(tr, out var root) && roots.Contains(root))
                subset.Add(tr);
        if (subset.Count == 0) return;
        var adj = BuildAdjacency(subset);
        var supported = new bool[subset.Count];
        var queue = new Queue<int>();
        for (int i = 0; i < subset.Count; i++)
        {
            var tr = subset[i];
            if (tr.position.y - tr.lossyScale.x * 0.5f < 0.07f)
            {
                supported[i] = true;
                queue.Enqueue(i);
            }
        }
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            foreach (int j in adj[i])
                if (!supported[j]) { supported[j] = true; queue.Enqueue(j); }
        }
        // Связные части без опоры — каждая падает одним куском.
        var seen = new bool[subset.Count];
        var components = new List<List<Transform>>();
        var supportedVoxels = new List<Transform>();
        for (int i = 0; i < subset.Count; i++)
        {
            if (supported[i]) { supportedVoxels.Add(subset[i]); continue; }
            if (seen[i]) continue;
            var comp = new List<Transform>();
            var q = new Queue<int>();
            seen[i] = true;
            q.Enqueue(i);
            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                comp.Add(subset[cur]);
                foreach (int j in adj[cur])
                    if (!supported[j] && !seen[j]) { seen[j] = true; q.Enqueue(j); }
            }
            components.Add(comp);
        }
        if (components.Count == 0) return;
        var fallenSet = new HashSet<Transform>();
        foreach (var comp in components)
            foreach (var tr in comp) fallenSet.Add(tr);
        _voxels.RemoveAll(t => fallenSet.Contains(t));

        int fallen = 0;
        foreach (var comp in components)
        {
            fallen += comp.Count;
            if (comp.Count <= 2)
            {
                foreach (var tr in comp)
                    MakeDebris(tr, Random.insideUnitSphere * 0.2f, 1f, 0.3f);
                continue;
            }
            Vector3 centroid = CentroidOf(comp);
            // Куда опрокидываться: от ближайшей опорной части наружу.
            Vector3 topple = Vector3.zero;
            float bestD = float.MaxValue;
            foreach (var sv in supportedVoxels)
            {
                float d = (sv.position - centroid).sqrMagnitude;
                if (d < bestD) { bestD = d; topple = centroid - sv.position; }
            }
            topple.y = 0f;
            if (topple.sqrMagnitude < 0.001f)
                topple = new Vector3(Random.Range(-1f, 1f), 0f, Random.Range(-1f, 1f));
            topple.Normalize();
            Vector3 velocity = topple * 0.45f + Vector3.up * 0.05f;
            Vector3 axis = Vector3.Cross(Vector3.up, topple).normalized;
            float spin = Mathf.Clamp(18f / Mathf.Sqrt(comp.Count), 0.35f, 1.1f);
            float avgSize = 0f;
            foreach (var tr in comp) avgSize += tr.localScale.x;
            avgSize /= comp.Count;
            float breakSpeed = Mathf.Clamp(3.6f + avgSize * 6f, 3.8f, 5.2f);
            // Совсем огромные части режем на несколько крупных кусков,
            // чтобы физика не захлебнулась, но не на отдельные воксели.
            if (comp.Count > 750)
                foreach (var group in ClusterByAdjacency(comp, 650))
                    MakeChunk(group, velocity, axis * spin, breakSpeed);
            else
                MakeChunk(comp, velocity, axis * spin, breakSpeed);
        }
        _destroyed += fallen;
        Play(_sndCrack, Mathf.Clamp01(0.3f + fallen / 400f), 0.75f);
    }

    static Vector3 CentroidOf(List<Transform> list)
    {
        Vector3 sum = Vector3.zero;
        float w = 0f;
        foreach (var tr in list)
        {
            float m = tr.localScale.x * tr.localScale.x * tr.localScale.x;
            sum += tr.position * m;
            w += m;
        }
        return w > 0f ? sum / w : Vector3.zero;
    }

    // Режет на связные куски не больше target вокселей; несвязные части
    // остаются отдельными кусками, воксели при разрезе не теряются.
    static List<List<Transform>> ClusterByAdjacency(List<Transform> list, int target)
    {
        var groups = new List<List<Transform>>();
        if (list.Count == 0) return groups;
        var adj = BuildAdjacency(list);
        var used = new bool[list.Count];
        for (int start = 0; start < list.Count; start++)
        {
            if (used[start]) continue;
            var group = new List<Transform>();
            var q = new Queue<int>();
            var queued = new HashSet<int> { start };
            q.Enqueue(start);
            while (q.Count > 0 && group.Count < target)
            {
                int cur = q.Dequeue();
                if (used[cur]) continue;
                used[cur] = true;
                group.Add(list[cur]);
                foreach (int j in adj[cur])
                    if (!used[j] && queued.Add(j)) q.Enqueue(j);
            }
            groups.Add(group);
        }
        return groups;
    }

    // Один твёрдый кусок: все воксели части — дети одного тела физики.
    // Застывший кусок (лежит на земле) тела физики не получает вовсе, пока
    // его снова не тронут, — куча кусков не грузит физику.
    GameObject MakeChunk(List<Transform> voxels, Vector3 velocity,
        Vector3 angularVelocity, float breakSpeed, bool settled = false,
        HashSet<Transform> barrelVoxels = null, Quaternion frame = default,
        bool hasFrame = false)
    {
        voxels.RemoveAll(t => t == null);
        if (voxels.Count == 0) return null;
        if (voxels.Count <= 2)
        {
            foreach (var tr in voxels)
                MakeDebris(tr, Random.insideUnitSphere * 0.2f, 1f, 0.3f, velocity);
            return null;
        }
        Vector3 centroid = CentroidOf(voxels);
        if (!hasFrame)
        {
            // Рамка куска: поворот человечка, если часть в основном от него,
            // иначе мировая — так коллайдеры сливаются в крупные коробки.
            var rootCounts = new Dictionary<Transform, int>();
            foreach (var tr in voxels)
                if (_voxelRoot.TryGetValue(tr, out var r) && r != null)
                    rootCounts[r] = rootCounts.TryGetValue(r, out int n) ? n + 1 : 1;
            frame = Quaternion.identity;
            foreach (var kv in rootCounts)
                if (kv.Value > voxels.Count / 2 && _worldRoot != null
                    && kv.Key != _worldRoot.transform)
                    frame = kv.Key.rotation;
        }

        var go = new GameObject("chunk");
        go.transform.position = centroid;
        go.transform.rotation = frame;
        var barrelSet = barrelVoxels != null
            ? new HashSet<Transform>(barrelVoxels) : new HashSet<Transform>();
        float mass = 0f;
        float radius = 0f;
        foreach (var tr in voxels)
        {
            if (_barrelVoxels.Remove(tr)) barrelSet.Add(tr);
            _voxelRoot.Remove(tr);
            float vs = tr.lossyScale.x;
            mass += Mathf.Max(0.15f, vs * vs * vs * 220f);
            radius = Mathf.Max(radius, Vector3.Distance(tr.position, centroid) + vs * 0.5f);
            tr.SetParent(go.transform, true);
        }
        AddChunkColliders(go, voxels, centroid, frame);
        var body = go.AddComponent<ChunkBody>();
        body.Game = this;
        body.Voxels = new List<Transform>(voxels);
        body.BreakSpeed = breakSpeed;
        body.BarrelVoxels = barrelSet;
        body.HasBarrel = barrelSet.Count > 0;
        body.Radius = radius;
        body.Settled = settled;
        body.BornAt = Time.time;
        if (!settled)
        {
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = mass;
            rb.drag = 0.05f;
            rb.angularDrag = 0.15f;
            rb.solverIterations = 6;
            rb.sleepThreshold = 0.35f;
            rb.maxDepenetrationVelocity = 3f;
            rb.velocity = velocity;
            rb.angularVelocity = angularVelocity;
            StartCoroutine(SettleChunk(go, rb));
        }
        _chunks.Add(go);
        while (_chunks.Count > ChunkLimit)
        {
            // Убираем самый старый застывший кусок, свежие не трогаем.
            int idx = _chunks.FindIndex(c => c != null && c != go
                && c.GetComponent<ChunkBody>() != null
                && c.GetComponent<ChunkBody>().Settled);
            if (idx < 0) break;
            Destroy(_chunks[idx]);
            _chunks.RemoveAt(idx);
        }
        return go;
    }

    // Коллайдеры куска: соседние воксели одного размера сливаем в крупные
    // коробки по сетке (стена, торс, ящик), иначе — коробка на воксель.
    List<BoxCollider> AddChunkColliders(GameObject chunk, List<Transform> voxels,
        Vector3 centroid, Quaternion frame)
    {
        var result = new List<BoxCollider>();
        float s = 0f;
        foreach (var tr in voxels) s += tr.localScale.x;
        s /= voxels.Count;
        bool uniform = true;
        foreach (var tr in voxels)
            if (Mathf.Abs(tr.localScale.x - s) > 0.012f) uniform = false;
        if (uniform)
        {
            var inv = Quaternion.Inverse(frame);
            Vector3 origin = inv * (voxels[0].position - centroid);
            var cells = new HashSet<Vector3Int>();
            bool onGrid = true;
            foreach (var tr in voxels)
            {
                Vector3 local = inv * (tr.position - centroid);
                var cell = new Vector3Int(
                    Mathf.RoundToInt((local.x - origin.x) / s),
                    Mathf.RoundToInt((local.y - origin.y) / s),
                    Mathf.RoundToInt((local.z - origin.z) / s));
                Vector3 snapped = origin + new Vector3(cell.x, cell.y, cell.z) * s;
                if ((snapped - local).magnitude > s * 0.35f) { onGrid = false; break; }
                cells.Add(cell);
            }
            if (onGrid && cells.Count >= voxels.Count / 2)
            {
                var boxes = new List<(Vector3Int min, Vector3Int dims)>();
                while (cells.Count > 0)
                {
                    Vector3Int min = default;
                    bool first = true;
                    foreach (var c in cells)
                        if (first || c.y < min.y || c.y == min.y
                            && (c.x < min.x || c.x == min.x && c.z < min.z))
                        { min = c; first = false; }
                    int dx = 1;
                    while (cells.Contains(min + new Vector3Int(dx, 0, 0))) dx++;
                    int dy = 1;
                    bool growY = true;
                    while (growY)
                    {
                        for (int x = 0; x < dx; x++)
                            if (!cells.Contains(min + new Vector3Int(x, dy, 0)))
                            { growY = false; break; }
                        if (growY) dy++;
                    }
                    int dz = 1;
                    bool growZ = true;
                    while (growZ)
                    {
                        for (int x = 0; x < dx && growZ; x++)
                        for (int y = 0; y < dy; y++)
                            if (!cells.Contains(min + new Vector3Int(x, y, dz)))
                            { growZ = false; break; }
                        if (growZ) dz++;
                    }
                    for (int x = 0; x < dx; x++)
                    for (int y = 0; y < dy; y++)
                    for (int z = 0; z < dz; z++)
                        cells.Remove(min + new Vector3Int(x, y, z));
                    boxes.Add((min, new Vector3Int(dx, dy, dz)));
                }
                if (boxes.Count <= 350)
                {
                    foreach (var (min, dims) in boxes)
                    {
                        var col = chunk.AddComponent<BoxCollider>();
                        col.center = origin + new Vector3(
                            min.x + (dims.x - 1) / 2f,
                            min.y + (dims.y - 1) / 2f,
                            min.z + (dims.z - 1) / 2f) * s;
                        col.size = new Vector3(dims.x, dims.y, dims.z) * s * 0.998f;
                        result.Add(col);
                    }
                    return result;
                }
            }
        }
        // Слишком рваный кусок: одна рамка-коллайдер вместо сотен коробок.
        // Целиться и ломать его всё равно можно по самим вокселям.
        var invF = Quaternion.Inverse(frame);
        Vector3 lo = Vector3.one * float.MaxValue;
        Vector3 hi = Vector3.one * float.MinValue;
        foreach (var tr in voxels)
        {
            Vector3 local = invF * (tr.position - centroid);
            float half = tr.lossyScale.x * 0.5f;
            lo = Vector3.Min(lo, local - Vector3.one * half);
            hi = Vector3.Max(hi, local + Vector3.one * half);
        }
        var frameCol = chunk.AddComponent<BoxCollider>();
        frameCol.center = (lo + hi) * 0.5f;
        frameCol.size = hi - lo;
        result.Add(frameCol);
        return result;
    }

    void OnChunkImpact(ChunkBody body, Collision collision)
    {
        if (body.Broken || Time.time - body.BornAt < 0.12f) return;
        float speed = collision.relativeVelocity.magnitude;
        Vector3 at = collision.contactCount > 0
            ? collision.GetContact(0).point : body.transform.position;
        if (speed < body.BreakSpeed)
        {
            if (speed > 1.6f)
            {
                Play(_sndThud, Mathf.Clamp01(speed / 6f), 0.8f);
                Dust(at, new Color(0.72f, 0.68f, 0.60f), 6);
            }
            return;
        }
        BreakChunk(body, at);
    }

    // Жёсткий удар: кусок раскалывается — мелкие части на обломки,
    // крупные на несколько меньших кусков, которые могут расколоться ещё.
    void BreakChunk(ChunkBody body, Vector3 at)
    {
        if (body.Broken) return;
        body.Broken = true;
        var rb = body.GetComponent<Rigidbody>();
        Vector3 vel = rb ? rb.velocity : Vector3.zero;
        Vector3 ang = rb ? rb.angularVelocity : Vector3.zero;
        Vector3 centroid = body.transform.position;
        var voxels = new List<Transform>();
        foreach (var tr in body.Voxels)
            if (tr != null) { tr.SetParent(null, true); voxels.Add(tr); }
        var barrelSet = body.BarrelVoxels;
        float breakSpeed = body.BreakSpeed;
        Quaternion frame = body.transform.rotation;
        _chunks.Remove(body.gameObject);
        Destroy(body.gameObject);
        Play(_sndCrack, 0.9f, 0.8f);
        Dust(at, new Color(0.75f, 0.70f, 0.62f), 16);
        if (voxels.Count <= 140)
        {
            bool barrelHit = false;
            foreach (var tr in voxels)
            {
                if (barrelSet != null && barrelSet.Contains(tr)) barrelHit = true;
                Vector3 v = vel + Vector3.Cross(ang, tr.position - centroid)
                    + Random.insideUnitSphere * 0.4f;
                MakeDebris(tr, tr.position - at, 0.6f, 0.35f, v);
            }
            if (barrelHit) StartCoroutine(BarrelBoom(centroid));
            return;
        }
        var rest = new List<Transform>();
        int shattered = 0;
        bool barrelShattered = false;
        foreach (var tr in voxels)
        {
            if (shattered < 50 && Vector3.Distance(tr.position, at) < 0.28f)
            {
                shattered++;
                if (barrelSet != null && barrelSet.Contains(tr)) barrelShattered = true;
                Vector3 v = vel + Vector3.Cross(ang, tr.position - centroid)
                    + Random.insideUnitSphere * 0.5f;
                MakeDebris(tr, tr.position - at, 0.6f, 0.35f, v);
            }
            else rest.Add(tr);
        }
        if (barrelShattered) StartCoroutine(BarrelBoom(centroid));
        foreach (var group in ClusterByAdjacency(rest, 90))
        {
            Vector3 v = vel + new Vector3(Random.Range(-0.3f, 0.3f), 0.2f,
                Random.Range(-0.3f, 0.3f));
            Vector3 a = ang * 0.75f + Random.insideUnitSphere * 0.3f;
            var subBarrel = new HashSet<Transform>();
            if (barrelSet != null)
                foreach (var tr in group)
                    if (barrelSet.Contains(tr)) subBarrel.Add(tr);
            MakeChunk(group, v, a, Mathf.Max(2.7f, breakSpeed - 0.75f),
                false, subBarrel, frame, true);
        }
    }

    IEnumerator SettleChunk(GameObject go, Rigidbody rb)
    {
        yield return new WaitForSeconds(0.8f);
        float waited = 0f;
        while (go && rb && waited < 9f)
        {
            if (rb.IsSleeping()
                || rb.velocity.sqrMagnitude < 0.05f
                && rb.angularVelocity.sqrMagnitude < 0.12f)
            {
                var body = go.GetComponent<ChunkBody>();
                if (body) body.Settled = true;
                Destroy(rb); // кусок лёг, тела в физике больше нет
                yield break;
            }
            waited += 0.25f;
            yield return new WaitForSeconds(0.25f);
        }
        if (go && rb)
        {
            var body = go.GetComponent<ChunkBody>();
            if (body) body.Settled = true;
            Destroy(rb);
        }
    }

    static Vector3Int CellOf(Vector3 p, float cell) => new Vector3Int(
        Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));


    // Игрок сталкивается с вокселями как в Teardown: сквозь стены не пройти,
    // путь к целям надо проламывать. Низкие препятствия перешагиваются.
    void CollidePlayer()
    {
        const float radius = 0.34f;
        for (int pass = 0; pass < 2; pass++)
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            Vector3 v = tr.position;
            float half = tr.lossyScale.x * 0.5f;
            if (v.y + half < _playerPos.y + 0.38f) continue; // перешагнуть
            if (v.y - half > _playerPos.y + 1.72f) continue; // над головой
            float dx = _playerPos.x - v.x;
            float dz = _playerPos.z - v.z;
            float reach = radius + half * 0.85f;
            float d2 = dx * dx + dz * dz;
            if (d2 >= reach * reach || d2 < 0.000001f) continue;
            float d = Mathf.Sqrt(d2);
            _playerPos.x = v.x + dx / d * reach;
            _playerPos.z = v.z + dz / d * reach;
        }
    }

    // Высота опоры под ногами: можно стоять на ящиках, машине и кучах.
    float GroundHeight()
    {
        float best = 0f;
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            Vector3 v = tr.position;
            if (Mathf.Abs(v.x - _playerPos.x) > 0.34f) continue;
            if (Mathf.Abs(v.z - _playerPos.z) > 0.34f) continue;
            float top = v.y + tr.lossyScale.x * 0.5f;
            if (top > best && top <= _playerPos.y + 0.55f) best = top;
        }
        foreach (var d in _debris)
        {
            if (!d) continue;
            Vector3 v = d.transform.position;
            if (Mathf.Abs(v.x - _playerPos.x) > 0.34f) continue;
            if (Mathf.Abs(v.z - _playerPos.z) > 0.34f) continue;
            float top = v.y + d.transform.localScale.x * 0.5f;
            if (top > best && top <= _playerPos.y + 0.55f) best = top;
        }
        return best;
    }

    // ---------- Игрок и HUD ----------
    void ApplyCamera(float bob)
    {
        _cam.transform.position = _playerPos + Vector3.up * (EyeHeight + bob);
        _cam.transform.rotation = Quaternion.Euler(_pitch - _kick * 1.6f, _yaw, _kick * 0.4f);
    }

    void Update()
    {
        float dt = Time.deltaTime;
        UpdateParticles(dt);
        _swingCooldown -= dt;
        _shotCooldown -= dt;
        _kick = Mathf.Max(0f, _kick - dt * 5f);
        if (_flash && _flash.intensity > 0f)
            _flash.intensity = Mathf.Max(0f, _flash.intensity - dt * 22f);

        // Люди слегка покачиваются — живые, а не манекены
        for (int i = 0; i < _humans.Count; i++)
        {
            var h = _humans[i];
            if (!h) continue;
            float ph = _humanPhase[i];
            float baseYaw = (i * 37 % 25) - 12f;
            h.transform.rotation = Quaternion.Euler(
                Mathf.Sin(Time.time * 1.1f + ph) * 0.7f,
                baseYaw + Mathf.Sin(Time.time * 0.45f + ph) * 4f,
                Mathf.Sin(Time.time * 0.9f + ph * 2f) * 0.9f);
        }

        if (!_shotMode)
        {
            if (!_locked && Input.GetMouseButtonDown(0))
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                _locked = true;
            }
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
                _locked = false;
            }
            if (_locked)
            {
                _yaw += Input.GetAxis("Mouse X") * 2.2f;
                _pitch = Mathf.Clamp(_pitch - Input.GetAxis("Mouse Y") * 2.2f, -85f, 85f);
            }

            var input = new Vector3(Input.GetAxisRaw("Horizontal"), 0f, Input.GetAxisRaw("Vertical"));
            float speed = Input.GetKey(KeyCode.LeftShift) ? 7.5f : 4.2f;
            var fwd = Quaternion.Euler(0f, _yaw, 0f) * Vector3.forward;
            var right = Quaternion.Euler(0f, _yaw, 0f) * Vector3.right;
            var wish = (right * input.x + fwd * input.z);
            if (wish.sqrMagnitude > 1f) wish.Normalize();
            _playerPos += wish * speed * dt;
            _playerPos.x = Mathf.Clamp(_playerPos.x, -13f, 13f);
            _playerPos.z = Mathf.Clamp(_playerPos.z, -11f, 13f);
            CollidePlayer();

            if (_grounded && Input.GetKeyDown(KeyCode.Space)) { _velY = 4.6f; _grounded = false; }
            _velY -= 12f * dt;
            _playerPos.y += _velY * dt;
            float groundH = GroundHeight();
            if (_playerPos.y <= groundH)
            {
                _playerPos.y = groundH;
                _velY = 0f;
                _grounded = true;
            }
            else _grounded = false;

            if (Input.GetKeyDown(KeyCode.Alpha1)) Equip(1);
            if (Input.GetKeyDown(KeyCode.Alpha2)) Equip(2);
            if (Input.GetKeyDown(KeyCode.Alpha3)) Equip(3);
            if (_locked && _weapon == 3 && Input.GetMouseButtonDown(0)
                && _bombThrowT >= 1f)
                ThrowBomb();
            if (_locked && _weapon == 1 && Input.GetMouseButton(0)
                && _swingT >= 1f && _swingCooldown <= 0f)
            {
                _swingT = 0f;
                _swingHitDone = false;
                _swingCooldown = 0.32f;
            }
            if (_locked && _weapon == 2 && Input.GetMouseButton(0))
                FireShotgun();
            if (Input.GetKeyDown(KeyCode.G) && Physics.Raycast(_cam.transform.position,
                    _cam.transform.forward, out var hit2, 60f))
                ExplodeAt(hit2.point, 2.6f, 13f);
            if (Input.GetKeyDown(KeyCode.R))
            {
                _destroyed = 0;
                _playerPos = new Vector3(5.2f, 0f, 11.2f);
                _yaw = 196f; _pitch = -2f;
                BuildWorld();
                SpawnHumans();
                Equip(_weapon);
            }
        }

        bool moving = !_shotMode && _grounded &&
            (Mathf.Abs(Input.GetAxisRaw("Horizontal")) + Mathf.Abs(Input.GetAxisRaw("Vertical")) > 0f);
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.03f : 0f;
        ApplyCamera(bob);
        if (_weapon == 1) AnimateHammer(dt, moving);
        else if (_weapon == 2) AnimateShotgun(dt, moving);
        else AnimateBombTool(dt, moving);
    }

    static Texture2D _whiteTex;
    static void Rect(float x, float y, float w, float h, Color c)
    {
        if (_whiteTex == null)
        {
            _whiteTex = new Texture2D(1, 1);
            _whiteTex.SetPixel(0, 0, Color.white);
            _whiteTex.Apply();
        }
        GUI.color = c;
        GUI.DrawTexture(new UnityEngine.Rect(x, y, w, h), _whiteTex);
        GUI.color = Color.white;
    }

    GUIStyle _titleStyle, _smallStyle, _hintStyle, _timerStyle, _msgStyle, _toolStyle;

    // HUD как в Teardown: инструменты справа внизу, прицел, счётчик.
    void OnGUI()
    {
        if (_shotMode && !_shotHud) return;
        float cx = Screen.width / 2f, cy = Screen.height / 2f;
        var dark = new Color(0f, 0f, 0f, 0.55f);
        var lite = new Color(1f, 1f, 1f, 0.92f);
        Rect(cx - 1.5f, cy - 1.5f, 3f, 3f, lite);
        Rect(cx - 13f, cy - 1f, 8f, 2f, dark); Rect(cx - 12f, cy - 0.5f, 7f, 1f, lite);
        Rect(cx + 5f, cy - 1f, 8f, 2f, dark); Rect(cx + 5f, cy - 0.5f, 7f, 1f, lite);
        Rect(cx - 1f, cy - 13f, 2f, 8f, dark); Rect(cx - 0.5f, cy - 12f, 1f, 7f, lite);
        Rect(cx - 1f, cy + 5f, 2f, 8f, dark); Rect(cx - 0.5f, cy + 5f, 1f, 7f, lite);

        if (_titleStyle == null)
        {
            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 21, fontStyle = FontStyle.Bold,
                normal = { textColor = Color.white },
            };
            _smallStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 15,
                normal = { textColor = new Color(1f, 1f, 1f, 0.94f) },
            };
            _hintStyle = new GUIStyle(_smallStyle) { alignment = TextAnchor.MiddleCenter };
            _timerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 44, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = new Color(1f, 0.25f, 0.18f) },
            };
            _msgStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 24, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = Color.white },
            };
            _toolStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14, fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                normal = { textColor = Color.white },
            };
        }

        Rect(14f, 12f, 300f, 62f, new Color(0f, 0f, 0f, 0.42f));
        GUI.Label(new UnityEngine.Rect(26f, 18f, 280f, 28f),
            "VoxelHuman", _titleStyle);
        GUI.Label(new UnityEngine.Rect(26f, 46f, 280f, 22f),
            "Свободное разрушение", _smallStyle);

        // Сообщение по центру (например, кончились патроны)
        if (Time.time < _messageUntil && _message.Length > 0)
        {
            float w = Mathf.Min(Screen.width - 60f, 920f);
            Rect((Screen.width - w) / 2f, 92f, w, 44f, new Color(0f, 0f, 0f, 0.42f));
            GUI.Label(new UnityEngine.Rect((Screen.width - w) / 2f, 99f, w, 32f),
                _message, _msgStyle);
        }

        // Инструменты справа внизу, как в Teardown
        string[] tools = { "1 Кувалда", "2 Дробовик " + _shells, "3 Бомба " + _bombs };
        for (int i = 0; i < 3; i++)
        {
            float x = Screen.width - 14f - (3 - i) * 146f;
            float y = Screen.height - 58f;
            bool active = _weapon == i + 1;
            Rect(x, y, 138f, 44f, active
                ? new Color(0.95f, 0.72f, 0.15f, 0.88f)
                : new Color(0f, 0f, 0f, 0.42f));
            var style = new GUIStyle(_toolStyle)
            {
                normal = { textColor = active ? Color.black : Color.white },
            };
            GUI.Label(new UnityEngine.Rect(x, y + 10f, 138f, 26f), tools[i], style);
        }
        var countStyle = new GUIStyle(_smallStyle)
            { alignment = TextAnchor.MiddleRight };
        Rect(Screen.width - 330f, Screen.height - 88f, 316f, 24f,
            new Color(0f, 0f, 0f, 0.35f));
        GUI.Label(new UnityEngine.Rect(Screen.width - 338f, Screen.height - 86f, 316f, 22f),
            "Разрушено вокселей: " + _destroyed, countStyle);

        string hint = _locked
            ? "WASD  Space — прыжок  Shift — бег  G — взрыв  R — заново"
            : "Кликни, чтобы захватить мышь и играть";
        float hw = Mathf.Min(Screen.width - 460f, 620f);
        if (hw > 200f)
        {
            Rect(14f, Screen.height - 52f, hw, 36f, new Color(0f, 0f, 0f, 0.38f));
            GUI.Label(new UnityEngine.Rect(14f, Screen.height - 46f, hw, 26f),
                hint, _hintStyle);
        }
    }

}
