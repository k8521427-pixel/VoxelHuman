using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// VoxelHuman — игра в стиле Teardown: воксельные люди и окружение разрушаются
// на кубики. Вся сцена строится кодом, сцена-пустышка достаточна.
// v0.5: поиграл сам и улучшил слабое — окружение (улица, здание, деревья,
// бочки), обрушение частей без опоры, покачивание людей, пыль и звуки ударов,
// вспышка и дым взрыва, HUD с прицелом и счётчиком разрушенных вокселей.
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
    readonly Dictionary<Transform, int> _rootVoxelCount = new Dictionary<Transform, int>();
    readonly List<AudioSource> _audio = new List<AudioSource>();
    GameObject _worldRoot;
    Camera _cam;
    Light _flash;
    int _destroyed;
    float _kick;
    bool _collapseQueued;

    // Игрок
    Vector3 _playerPos = new Vector3(0f, 0f, 8.6f);
    float _velY;
    bool _grounded = true;
    float _yaw = 180f, _pitch = -2f;
    bool _locked;

    // Молоток
    Transform _hammer;
    float _swingT = 1f;               // 1 = покой
    bool _swingHitDone;
    float _swingCooldown;

    bool _shotMode;
    AudioClip _sndThud, _sndCrack, _sndBoom, _sndPop;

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
        MakeSounds();
        BuildWorld();
        SpawnHumans();
        BuildHammer();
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

    // Кадры для проверки: overview / hit / boom / close.
    IEnumerator Shot(float delay, string path, string mode)
    {
        if (mode == "overview")
        {
            _playerPos = new Vector3(6.4f, 2.6f, 9.5f);
            _yaw = 215f; _pitch = 14f;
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

    static GameObject Cube(Vector3 pos, Vector3 scale, Color color, Transform parent)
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
        go.AddComponent<MeshRenderer>().sharedMaterial = Mat(color);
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
        RenderSettings.ambientSkyColor = new Color(0.45f, 0.52f, 0.65f);
        RenderSettings.ambientEquatorColor = new Color(0.38f, 0.37f, 0.34f);
        RenderSettings.ambientGroundColor = new Color(0.32f, 0.30f, 0.25f);
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.74f, 0.82f, 0.92f);
        RenderSettings.fogStartDistance = 28f;
        RenderSettings.fogEndDistance = 80f;
        QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
        QualitySettings.shadowDistance = 50f;
        QualitySettings.shadowCascades = 4;
        if (GameObject.Find("Sun") == null)
        {
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.18f;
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
        _cam.nearClipPlane = 0.04f;
        _cam.farClipPlane = 160f;
        if (_cam.GetComponent<AudioListener>() == null)
            _cam.gameObject.AddComponent<AudioListener>();
        ApplyCamera(0f);

        if (_worldRoot) Destroy(_worldRoot);
        _worldRoot = new GameObject("World");
        _voxels.RemoveAll(t => t == null || !t.IsChildOf(_worldRoot.transform) && t.parent == null);
        _voxels.Clear();
        _barrelVoxels.Clear();
        _rootVoxelCount.Clear();
        var world = _worldRoot.transform;

        BuildGround(world);
        BuildBuilding(world);
        BuildTrees(world);
        BuildClouds(world);

        // Ящики из вокселей 0,1 м — пирамида слева
        var wood = new Color(0.62f, 0.45f, 0.28f);
        var woodDark = new Color(0.48f, 0.34f, 0.20f);
        for (int i = 0; i < 3; i++)
        for (int j = 0; j <= i; j++)
            VoxelCrate(world, new Vector3(-4.8f + i * 0.62f, 0.3f + j * 0.62f, -1.5f), 0.6f, wood, woodDark);
        // Кирпичная стена справа
        var brick = new Color(0.62f, 0.30f, 0.24f);
        var brickDark = Color.Lerp(brick, Color.black, 0.10f);
        var mortar = new Color(0.78f, 0.74f, 0.68f);
        for (int x = 0; x < 32; x++)
        for (int y = 0; y < 20; y++)
        {
            Color c = y % 5 == 4 ? mortar : ((x + y) & 1) == 0 ? brick : brickDark;
            VoxelBlock(world, new Vector3(3.6f + x * 0.1f, 0.05f + y * 0.1f, -2.4f), 0.1f, c);
        }
        // Красные бочки: взрываются, если их разбить
        BuildBarrel(world, new Vector3(-3.4f, 0f, 1.8f));
        BuildBarrel(world, new Vector3(-2.75f, 0f, 2.15f));
        BuildBarrel(world, new Vector3(4.6f, 0f, 0.6f));
        // Фонарный столб
        BuildLamp(world, new Vector3(6.2f, 0f, 3.4f));
        BuildLamp(world, new Vector3(-6.2f, 0f, 3.4f));

        AddHitBox(world, new Vector3(-4.2f, 0.9f, -1.5f), new Vector3(2.2f, 1.9f, 0.8f));
        AddHitBox(world, new Vector3(5.15f, 1.0f, -2.4f), new Vector3(3.3f, 2.1f, 0.3f));
        AddHitBox(world, new Vector3(0f, 2.2f, -7.6f), new Vector3(15f, 4.6f, 0.6f));
    }

    void BuildGround(Transform world)
    {
        var asphalt = new Color(0.23f, 0.23f, 0.25f);
        var asphalt2 = new Color(0.25f, 0.25f, 0.27f);
        var sidewalk = new Color(0.58f, 0.57f, 0.54f);
        var sidewalk2 = new Color(0.54f, 0.53f, 0.50f);
        var grass = new Color(0.32f, 0.52f, 0.26f);
        var grass2 = new Color(0.29f, 0.48f, 0.24f);
        var line = new Color(0.92f, 0.90f, 0.82f);
        for (int x = -14; x < 14; x++)
        for (int z = -12; z < 14; z++)
        {
            Color c;
            if (z >= 5) // дорога спереди, с разметкой
                c = z == 8 && (x & 1) == 0 ? line : ((x + z) & 1) == 0 ? asphalt : asphalt2;
            else if (z >= 3) // тротуар
                c = ((x + z) & 1) == 0 ? sidewalk : sidewalk2;
            else // газон, где стоят люди
                c = ((x * 7 + z * 13) & 3) == 0 ? grass2 : grass;
            Cube(new Vector3(x + 0.5f, -0.25f, z + 0.5f), new Vector3(1f, 0.5f, 1f), c, world)
                .AddComponent<BoxCollider>();
        }
    }

    // Фасад здания сзади: воксели 0,2 м, окна, дверь, вывеска, крыша.
    void BuildBuilding(Transform world)
    {
        var wall = new Color(0.82f, 0.72f, 0.58f);
        var wallDark = Color.Lerp(wall, Color.black, 0.08f);
        var glass = new Color(0.35f, 0.55f, 0.72f);
        var glassDark = new Color(0.22f, 0.38f, 0.55f);
        var frame = new Color(0.92f, 0.90f, 0.86f);
        var roof = new Color(0.45f, 0.28f, 0.22f);
        const float s = 0.2f;
        for (int x = 0; x < 72; x++)
        for (int y = 0; y < 24; y++)
        {
            float wx = -7.2f + x * s;
            float wy = 0.1f + y * s;
            Color c = (x + y) % 7 == 0 ? wallDark : wall;
            // Окна: сетка 3 ряда
            int col = x / 12, row = y / 8;
            int lx = x % 12, ly = y % 8;
            bool window = row < 3 && lx >= 3 && lx <= 8 && ly >= 3 && ly <= 6 && y > 5;
            if (window)
                c = lx == 3 || lx == 8 || ly == 3 || ly == 6 ? frame
                    : (lx + ly) % 3 == 0 ? glassDark : glass;
            // Дверь и витрины первого этажа
            if (y < 11 && x >= 33 && x <= 38) c = new Color(0.30f, 0.20f, 0.14f);
            else if (y >= 2 && y < 9 && ((x >= 8 && x <= 26) || (x >= 45 && x <= 63)))
                c = x % 6 == 0 ? frame : glassDark;
            VoxelBlock(world, new Vector3(wx, wy, -7.6f), s, c);
        }
        // Крыша и карниз (не разрушаются, чтобы фасад не падал целиком от чиха)
        Cube(new Vector3(0f, 4.95f, -7.9f), new Vector3(15f, 0.3f, 1.6f), roof, world);
        Cube(new Vector3(0f, 4.72f, -7.45f), new Vector3(15f, 0.16f, 0.5f), frame, world);
        // Вывеска над витринами
        Cube(new Vector3(0f, 2.35f, -7.42f), new Vector3(6.4f, 0.55f, 0.14f),
            new Color(0.85f, 0.30f, 0.22f), world);
        // Навес над дверью
        var awning = Cube(new Vector3(0f, 2.28f, -7.0f), new Vector3(1.8f, 0.08f, 1.1f),
            new Color(0.20f, 0.55f, 0.45f), world);
        awning.transform.localRotation = Quaternion.Euler(-14f, 0f, 0f);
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
            for (int y = 0; y < 16; y++)
                VoxelBlock(world, at + new Vector3(0f, 0.075f + y * 0.15f, 0f), 0.15f, trunk);
            for (int x = -4; x <= 4; x++)
            for (int y = 0; y <= 6; y++)
            for (int z = -4; z <= 4; z++)
            {
                float d = (x * x + z * z) / 16f + Mathf.Pow(y - 3f, 2f) / 12f;
                if (d > 1f || rng.NextDouble() < 0.18) continue;
                VoxelBlock(world, at + new Vector3(x * 0.22f, 2.5f + y * 0.22f, z * 0.22f),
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
                    new Vector3(rng.Next(18, 34) / 10f, 0.8f, 1.6f), white, world);
        }
        // Далёкие дома-силуэты
        var far = new Color(0.62f, 0.68f, 0.78f);
        for (int i = 0; i < 9; i++)
        {
            float h = 6f + (i * 37 % 9);
            Cube(new Vector3(-30f + i * 7.5f, h / 2f, -30f), new Vector3(5.5f, h, 4f), far, world);
        }
    }

    void BuildBarrel(Transform world, Vector3 at)
    {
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
        AddHitBox(world, at + new Vector3(0f, 0.45f, 0f), new Vector3(0.55f, 0.95f, 0.55f));
    }

    void BuildLamp(Transform world, Vector3 at)
    {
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

    static void AddHitBox(Transform parent, Vector3 pos, Vector3 size)
    {
        var go = new GameObject("hitbox");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        go.AddComponent<BoxCollider>().size = size;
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

    // Удар: цель по самим вокселям вдоль луча прицела (надёжно, как в v0.4).
    void HammerHit()
    {
        Vector3 origin = _cam.transform.position;
        Vector3 dir = _cam.transform.forward;
        Transform best = null;
        float bestT = float.MaxValue;
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            Vector3 to = tr.position - origin;
            float t = Vector3.Dot(to, dir);
            if (t < 0.15f || t > HammerReach || t >= bestT) continue;
            float perp = (to - dir * t).magnitude;
            float tol = Mathf.Max(0.065f, tr.localScale.x * 0.8f);
            if (perp > tol) continue;
            best = tr;
            bestT = t;
        }
        if (best != null)
        {
            if (Physics.Raycast(origin, dir, out var block, bestT - 0.12f)
                && block.collider.gameObject.name != "hitbox")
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
            Transform nearest = null;
            float nd = 0.5f;
            foreach (var tr in _voxels)
            {
                if (tr == null) continue;
                float d = Vector3.Distance(tr.position, hit.point);
                if (d < nd) { nd = d; nearest = tr; }
            }
            if (nearest != null)
            {
                Chip(nearest.position, ChipRadius);
                Dust(nearest.position, Color.gray, 10);
                Play(_sndCrack, 0.7f);
                _kick = 0.55f;
                return;
            }
        }
        Play(_sndPop, 0.12f, 0.6f); // свист мимо
    }

    // Пыль и мелкие крошки в точке удара.
    void Dust(Vector3 at, Color color, int count)
    {
        for (int i = 0; i < count; i++)
        {
            float s = Random.Range(0.015f, 0.045f);
            var go = Cube(at, Vector3.one * s,
                Color.Lerp(color, Color.white, Random.Range(0f, 0.35f)), null);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 0.05f;
            rb.AddForce(Random.insideUnitSphere * 1.6f + Vector3.up * 1.2f, ForceMode.Impulse);
            rb.AddTorque(Random.insideUnitSphere * 8f, ForceMode.Impulse);
            StartCoroutine(ShrinkAndDestroy(go, Random.Range(0.5f, 0.9f)));
        }
    }

    IEnumerator ShrinkAndDestroy(GameObject go, float life)
    {
        yield return new WaitForSeconds(life * 0.7f);
        float t = 0f;
        Vector3 start = go.transform.localScale;
        while (t < life * 0.3f && go)
        {
            t += Time.deltaTime;
            go.transform.localScale = start * Mathf.Max(0f, 1f - t / (life * 0.3f));
            yield return null;
        }
        if (go) Destroy(go);
    }

    public void Chip(Vector3 point, float radius)
    {
        if (Detach(point, radius, 0.7f) > 0) { QueueCollapse(); return; }
        Transform nearest = null;
        float nd = radius + 0.35f;
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            float d = Vector3.Distance(tr.position, point);
            if (d < nd) { nd = d; nearest = tr; }
        }
        if (nearest != null) { Detach(nearest.position, 0.01f, 0.7f); QueueCollapse(); }
    }

    public void ExplodeAt(Vector3 center, float radius, float force)
    {
        Detach(center, radius, force);
        _flash.transform.position = center + Vector3.up * 0.4f;
        _flash.intensity = 6f;
        Play(_sndBoom, 1f);
        _kick = Mathf.Max(_kick, 1.4f);
        // Дым и искры
        for (int i = 0; i < 22; i++)
        {
            float s = Random.Range(0.08f, 0.22f);
            var c = i < 7 ? new Color(1f, 0.62f, 0.25f) : new Color(0.32f, 0.31f, 0.30f);
            var go = Cube(center + Random.insideUnitSphere * 0.5f, Vector3.one * s, c, null);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 0.05f;
            rb.useGravity = i < 7;
            rb.AddForce(Random.insideUnitSphere * 3.2f + Vector3.up * 2.6f, ForceMode.Impulse);
            StartCoroutine(ShrinkAndDestroy(go, Random.Range(0.7f, 1.5f)));
        }
        QueueCollapse();
    }

    int Detach(Vector3 center, float radius, float force)
    {
        int count = 0;
        float r2 = radius * radius;
        var barrelHits = new List<Vector3>();
        for (int i = _voxels.Count - 1; i >= 0; i--)
        {
            var tr = _voxels[i];
            if (tr == null) { _voxels.RemoveAt(i); continue; }
            Vector3 p = tr.position;
            Vector3 dir = p - center;
            if (dir.sqrMagnitude > r2) continue;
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

    IEnumerator BarrelBoom(Vector3 at)
    {
        yield return new WaitForSeconds(0.12f);
        ExplodeAt(at, 2.4f, 12f);
    }

    void MakeDebris(Transform tr, Vector3 dir, float radius, float force)
    {
        var go = tr.gameObject;
        go.transform.SetParent(null, true);
        if (go.GetComponent<BoxCollider>() == null) go.AddComponent<BoxCollider>();
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = 0.4f;
        float falloff = radius > 0.01f ? 1f - Mathf.Clamp01(dir.magnitude / radius) : 0f;
        rb.AddForce((dir.normalized + Vector3.up * 0.45f) * force * (0.3f + falloff),
            ForceMode.Impulse);
        rb.AddTorque(Random.insideUnitSphere * 5f, ForceMode.Impulse);
        StartCoroutine(ShrinkAndDestroy(go, Random.Range(6f, 10f)));
    }

    // ---------- Обрушение: части без опоры на землю падают ----------
    void QueueCollapse()
    {
        if (_collapseQueued) return;
        _collapseQueued = true;
        StartCoroutine(CollapseSoon());
    }

    IEnumerator CollapseSoon()
    {
        yield return new WaitForSeconds(0.08f);
        _collapseQueued = false;
        Collapse();
    }

    void Collapse()
    {
        _voxels.RemoveAll(t => t == null);
        if (_voxels.Count == 0) return;
        // Пространственный хэш с ячейкой 0,24 м
        const float cell = 0.24f;
        var hash = new Dictionary<Vector3Int, List<int>>();
        for (int i = 0; i < _voxels.Count; i++)
        {
            var key = CellOf(_voxels[i].position, cell);
            if (!hash.TryGetValue(key, out var list)) hash[key] = list = new List<int>();
            list.Add(i);
        }
        var supported = new bool[_voxels.Count];
        var queue = new Queue<int>();
        for (int i = 0; i < _voxels.Count; i++)
        {
            var tr = _voxels[i];
            if (tr.position.y - tr.localScale.x * 0.5f < 0.07f)
            {
                supported[i] = true;
                queue.Enqueue(i);
            }
        }
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();
            var a = _voxels[i];
            var key = CellOf(a.position, cell);
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                if (!hash.TryGetValue(key + new Vector3Int(dx, dy, dz), out var list)) continue;
                foreach (int j in list)
                {
                    if (supported[j]) continue;
                    var b = _voxels[j];
                    float reach = (a.localScale.x + b.localScale.x) * 0.5f + 0.035f;
                    if ((a.position - b.position).sqrMagnitude <= reach * reach)
                    {
                        supported[j] = true;
                        queue.Enqueue(j);
                    }
                }
            }
        }
        int fallen = 0;
        for (int i = _voxels.Count - 1; i >= 0; i--)
        {
            if (supported[i]) continue;
            var tr = _voxels[i];
            _voxels.RemoveAt(i);
            _barrelVoxels.Remove(tr);
            MakeDebris(tr, Random.insideUnitSphere * 0.2f, 1f, 0.35f);
            fallen++;
        }
        if (fallen > 0)
        {
            _destroyed += fallen;
            Play(_sndCrack, Mathf.Clamp01(0.3f + fallen / 400f), 0.75f);
        }
    }

    static Vector3Int CellOf(Vector3 p, float cell) => new Vector3Int(
        Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));

    // ---------- Игрок и HUD ----------
    void ApplyCamera(float bob)
    {
        _cam.transform.position = _playerPos + Vector3.up * (EyeHeight + bob);
        _cam.transform.rotation = Quaternion.Euler(_pitch - _kick * 1.6f, _yaw, _kick * 0.4f);
    }

    void Update()
    {
        float dt = Time.deltaTime;
        _swingCooldown -= dt;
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
            _playerPos.x = Mathf.Clamp(_playerPos.x, -12.5f, 12.5f);
            _playerPos.z = Mathf.Clamp(_playerPos.z, -6.4f, 12.5f);

            if (_grounded && Input.GetKeyDown(KeyCode.Space)) { _velY = 4.6f; _grounded = false; }
            _velY -= 12f * dt;
            _playerPos.y += _velY * dt;
            if (_playerPos.y <= 0f) { _playerPos.y = 0f; _velY = 0f; _grounded = true; }

            if (_locked && Input.GetMouseButton(0) && _swingT >= 1f && _swingCooldown <= 0f)
            {
                _swingT = 0f;
                _swingHitDone = false;
                _swingCooldown = 0.32f;
            }
            if (Input.GetKeyDown(KeyCode.G) && Physics.Raycast(_cam.transform.position,
                    _cam.transform.forward, out var hit2, 60f))
                ExplodeAt(hit2.point, 2.6f, 13f);
            if (Input.GetKeyDown(KeyCode.R))
            {
                _destroyed = 0;
                BuildWorld();
                SpawnHumans();
                BuildHammer();
            }
        }

        bool moving = !_shotMode && _grounded &&
            (Mathf.Abs(Input.GetAxisRaw("Horizontal")) + Mathf.Abs(Input.GetAxisRaw("Vertical")) > 0f);
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.03f : 0f;
        ApplyCamera(bob);
        AnimateHammer(dt, moving);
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

    void OnGUI()
    {
        if (_shotMode) return;
        float cx = Screen.width / 2f, cy = Screen.height / 2f;
        // Прицел: точка и четыре штриха с тёмной обводкой
        var dark = new Color(0f, 0f, 0f, 0.55f);
        var lite = new Color(1f, 1f, 1f, 0.92f);
        Rect(cx - 1.5f, cy - 1.5f, 3f, 3f, lite);
        Rect(cx - 13f, cy - 1f, 8f, 2f, dark); Rect(cx - 12f, cy - 0.5f, 7f, 1f, lite);
        Rect(cx + 5f, cy - 1f, 8f, 2f, dark); Rect(cx + 5f, cy - 0.5f, 7f, 1f, lite);
        Rect(cx - 1f, cy - 13f, 2f, 8f, dark); Rect(cx - 0.5f, cy - 12f, 1f, 7f, lite);
        Rect(cx - 1f, cy + 5f, 2f, 8f, dark); Rect(cx - 0.5f, cy + 5f, 1f, 7f, lite);

        var title = new GUIStyle(GUI.skin.label)
        {
            fontSize = 22, fontStyle = FontStyle.Bold,
            normal = { textColor = Color.white },
        };
        var small = new GUIStyle(GUI.skin.label)
        {
            fontSize = 14,
            normal = { textColor = new Color(1f, 1f, 1f, 0.92f) },
        };
        Rect(14f, 12f, 330f, 66f, new Color(0f, 0f, 0f, 0.38f));
        GUI.Label(new UnityEngine.Rect(26f, 18f, 320f, 30f), "VoxelHuman", title);
        GUI.Label(new UnityEngine.Rect(26f, 48f, 320f, 24f),
            "Разрушено вокселей: " + _destroyed, small);

        string hint = _locked
            ? "ЛКМ — молоток   G — взрыв   R — заново   WASD — движение   Space — прыжок   Shift — бег   Esc — курсор"
            : "Кликни, чтобы захватить мышь и играть";
        var hintStyle = new GUIStyle(small) { alignment = TextAnchor.MiddleCenter };
        float w = Mathf.Min(Screen.width - 40f, 860f);
        Rect((Screen.width - w) / 2f, Screen.height - 52f, w, 36f, new Color(0f, 0f, 0f, 0.38f));
        GUI.Label(new UnityEngine.Rect((Screen.width - w) / 2f, Screen.height - 46f, w, 26f),
            hint, hintStyle);
    }
}
