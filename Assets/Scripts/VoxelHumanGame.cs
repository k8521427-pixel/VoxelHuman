using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// VoxelHuman — прототип в стиле Teardown: воксельные люди разрушаются на кубики.
// Вся сцена строится кодом, сцена-пустышка достаточна.
// v0.4: воксели вплотную без щелей и без случайных оттенков (цельная
// поверхность как в Teardown), удар молотком надёжно отламывает каждый раз:
// цель ищется по самим вокселям вдоль луча прицела, а не по невидимому хитбоксу.
public class VoxelHumanGame : MonoBehaviour
{
    static readonly Dictionary<Color, Material> Mats = new Dictionary<Color, Material>();
    static Mesh _cube;

    const float Vox = 0.05f;          // размер вокселя, м (как в Teardown — мелко)
    const float EyeHeight = 1.7f;
    const float HammerReach = 3.6f;
    const float ChipRadius = 0.15f;   // молоток отламывает понемногу

    readonly List<GameObject> _humans = new List<GameObject>();
    readonly List<Transform> _voxels = new List<Transform>(); // все разрушаемые воксели
    GameObject _worldRoot;
    Camera _cam;

    // Игрок
    Vector3 _playerPos = new Vector3(0f, 0f, 7.2f);
    float _velY;
    bool _grounded = true;
    float _yaw = 180f, _pitch = -4f;
    bool _locked;
    Vector3 _bobPhase;

    // Молоток
    Transform _hammer;
    float _swingT = 1f;               // 1 = покой
    bool _swingHitDone;
    float _swingCooldown;

    bool _shotMode;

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
                StartCoroutine(Shot(delay, args[i + 2]));
            }
        }
    }

    // Кадр для проверки: подходим к центральному человечку, бьём молотком по груди,
    // снимаем момент с молотком в кадре и отлетающими вокселями.
    IEnumerator Shot(float delay, string path)
    {
        _playerPos = new Vector3(0.55f, 0f, 2.7f);
        _yaw = 180f + 12f;
        _pitch = 5f; // положительный pitch = взгляд вниз
        ApplyCamera(0f);
        yield return new WaitForSeconds(0.6f);
        _swingT = 0f;
        _swingHitDone = false;
        yield return new WaitForSeconds(0.14f); // молоток в ударе
        Chip(new Vector3(0f, 1.25f, 0.1f), ChipRadius);
        yield return new WaitForSeconds(Mathf.Max(0.05f, delay));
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
        return go;
    }

    void BuildWorld()
    {
        // Свет как в Teardown: тёплое солнце, мягкие тени, небо даёт заполнение,
        // плоские цвета без бликов — поверхность читается цельной.
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.42f, 0.48f, 0.58f);
        RenderSettings.ambientEquatorColor = new Color(0.33f, 0.33f, 0.31f);
        RenderSettings.ambientGroundColor = new Color(0.30f, 0.28f, 0.24f);
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.72f, 0.80f, 0.90f);
        RenderSettings.fogStartDistance = 25f;
        RenderSettings.fogEndDistance = 70f;
        QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
        QualitySettings.shadowDistance = 45f;
        QualitySettings.shadowCascades = 4;
        if (GameObject.Find("Sun") == null)
        {
            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.12f;
            sun.color = new Color(1f, 0.96f, 0.88f);
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.9f;
            sun.transform.rotation = Quaternion.Euler(52f, -35f, 0f);
        }

        _cam = Camera.main;
        if (_cam == null) _cam = new GameObject("Camera").AddComponent<Camera>();
        _cam.tag = "MainCamera";
        _cam.backgroundColor = new Color(0.72f, 0.80f, 0.90f);
        _cam.clearFlags = CameraClearFlags.SolidColor;
        _cam.nearClipPlane = 0.04f;
        ApplyCamera(0f);

        if (_worldRoot) Destroy(_worldRoot);
        _worldRoot = new GameObject("World");
        var world = _worldRoot.transform;
        // Земля-плитка в духе Teardown (не разрушается)
        for (int x = -10; x < 10; x++)
        for (int z = -10; z < 10; z++)
        {
            var c = ((x + z) & 1) == 0 ? new Color(0.30f, 0.32f, 0.28f) : new Color(0.29f, 0.31f, 0.27f);
            Cube(new Vector3(x + 0.5f, -0.25f, z + 0.5f), new Vector3(1f, 0.5f, 1f), c, world)
                .AddComponent<BoxCollider>();
        }
        // Ящики из мелких вокселей 0,1 м
        var wood = new Color(0.62f, 0.45f, 0.28f);
        var woodDark = new Color(0.48f, 0.34f, 0.20f);
        for (int i = 0; i < 3; i++)
        for (int j = 0; j <= i; j++)
            VoxelCrate(world, new Vector3(-4.8f + i * 0.62f, 0.3f + j * 0.62f, -1.5f), 0.6f, wood, woodDark);
        // Кирпичная стена из вокселей 0,1 м
        var brick = new Color(0.62f, 0.30f, 0.24f);
        for (int x = 0; x < 32; x++)
        for (int y = 0; y < 20; y++)
        {
            // Размер ровно равен шагу сетки: никаких щелей между вокселями.
            VoxelBlock(world, new Vector3(3.6f + x * 0.1f, 0.05f + y * 0.1f, -2.4f),
                0.1f, (y & 1) == 0 ? brick : Color.Lerp(brick, Color.black, 0.06f));
        }
        AddHitBox(world, new Vector3(-4.2f, 0.9f, -1.5f), new Vector3(2.2f, 1.9f, 0.8f));
        AddHitBox(world, new Vector3(5.15f, 1.0f, -2.4f), new Vector3(3.3f, 2.1f, 0.3f));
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

    // Невидимый коллайдер, чтобы молоток/взрыв находили точку попадания.
    static void AddHitBox(Transform parent, Vector3 pos, Vector3 size)
    {
        var go = new GameObject("hitbox");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        go.AddComponent<BoxCollider>().size = size;
    }

    void SpawnHumans()
    {
        foreach (var h in _humans) if (h) Destroy(h);
        _humans.Clear();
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
        int n = 0;
        for (int row = 0; row < 3; row++)
        for (int col = 0; col < 3; col++, n++)
            _humans.Add(BuildHuman(
                new Vector3((col - 1) * 1.9f, 0f, -row * 1.9f),
                shirts[n], pants[n], hairs[n]));
    }

    // Человечек ~1,8 м из вокселей 0,05 м, с лицом и деталями одежды.
    GameObject BuildHuman(Vector3 at, Color shirt, Color pants, Color hair)
    {
        var root = new GameObject("VoxelHuman");
        root.transform.position = at;
        var skin = new Color(0.96f, 0.76f, 0.60f);
        var skinDark = new Color(0.88f, 0.66f, 0.50f);
        const float v = Vox;

        // Клетки в словаре: деталь поверх тела ПЕРЕЗАПИСЫВАЕТ цвет клетки,
        // а не кладёт второй воксель в то же место. Раньше дубли оставались
        // после удара («не всегда ломается») и мерцали друг сквозь друга.
        var cells = new Dictionary<Vector3Int, Color>();
        void Box(int x0, int x1, int y0, int y1, int z0, int z1, Color c)
        {
            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            for (int z = z0; z <= z1; z++)
                cells[new Vector3Int(x, y, z)] = c;
        }
        void Put(int x, int y, int z, Color c) => Box(x, x, y, y, z, z, c);

        // Ноги и ботинки
        Box(-5, -2, 0, 15, -2, 1, pants);
        Box(2, 5, 0, 15, -2, 1, pants);
        Box(-5, -2, 0, 1, 2, 3, Color.black);
        Box(2, 5, 0, 1, 2, 3, Color.black);
        Box(-5, -2, 2, 2, -2, 1, Color.Lerp(pants, Color.white, 0.25f)); // отвороты
        Box(2, 5, 2, 2, -2, 1, Color.Lerp(pants, Color.white, 0.25f));
        // Торс: рубашка, ремень, пуговицы, карман
        Box(-5, 5, 16, 27, -2, 2, shirt);
        Box(-5, 5, 16, 16, -2, 2, new Color(0.20f, 0.14f, 0.10f));
        Put(0, 16, 2, new Color(0.85f, 0.70f, 0.25f)); // пряжка
        for (int y = 18; y <= 26; y += 2) Put(0, y, 2, Color.Lerp(shirt, Color.black, 0.45f));
        Box(2, 4, 23, 25, 2, 2, Color.Lerp(shirt, Color.black, 0.18f)); // карман
        Box(-5, 5, 27, 27, -2, 2, Color.Lerp(shirt, Color.black, 0.15f)); // воротник
        // Руки: рукава + кожа + кисти
        Box(-8, -7, 21, 27, -1, 1, shirt);
        Box(7, 8, 21, 27, -1, 1, shirt);
        Box(-8, -7, 15, 20, -1, 1, skin);
        Box(7, 8, 15, 20, -1, 1, skin);
        Box(-8, -7, 13, 14, -1, 1, skinDark);
        Box(7, 8, 13, 14, -1, 1, skinDark);
        // Шея и голова
        Box(-1, 1, 28, 28, -1, 1, skin);
        Box(-3, 3, 29, 35, -3, 3, skin);
        Box(-3, 3, 34, 35, -3, 3, hair);          // волосы сверху
        Box(-3, 3, 30, 35, -3, -3, hair);         // волосы сзади
        Box(-3, -3, 32, 35, -2, 2, hair);         // виски
        Box(3, 3, 32, 35, -2, 2, hair);
        Put(-4, 31, 0, skin); Put(4, 31, 0, skin); // уши
        // Лицо (спереди +z)
        Put(-2, 33, 3, hair); Put(-1, 33, 3, hair);   // брови
        Put(1, 33, 3, hair); Put(2, 33, 3, hair);
        Put(-2, 32, 3, Color.black); Put(2, 32, 3, Color.black); // глаза
        Put(0, 31, 4, skinDark);                       // нос
        Box(-1, 1, 30, 30, 3, 3, new Color(0.55f, 0.25f, 0.22f)); // рот
        Put(-3, 31, 3, new Color(0.95f, 0.62f, 0.55f)); // румянец
        Put(3, 31, 3, new Color(0.95f, 0.62f, 0.55f));

        // Спавним только поверхностные клетки, размер ровно равен шагу сетки:
        // воксели стоят вплотную, поверхность цельная, без щелей и оттенков-шахмат.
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

    // Рука с молотком внизу справа экрана (viewmodel, ребёнок камеры).
    void BuildHammer()
    {
        if (_hammer) Destroy(_hammer.gameObject);
        _hammer = new GameObject("Hammer").transform;
        _hammer.SetParent(_cam.transform, false);
        var skin = new Color(0.96f, 0.76f, 0.60f);
        var sleeve = new Color(0.20f, 0.45f, 0.75f);
        var wood = new Color(0.55f, 0.38f, 0.22f);
        var steel = new Color(0.55f, 0.58f, 0.62f);
        var steelDark = new Color(0.38f, 0.40f, 0.44f);

        // Предплечье с рукавом из нижнего правого угла
        var arm = Cube(new Vector3(0.10f, -0.16f, -0.10f), new Vector3(0.11f, 0.11f, 0.42f), sleeve, _hammer);
        arm.transform.localRotation = Quaternion.Euler(18f, -14f, 0f);
        var hand = Cube(new Vector3(0f, 0f, 0.02f), new Vector3(0.10f, 0.10f, 0.12f), skin, _hammer);
        hand.transform.localRotation = Quaternion.Euler(0f, 0f, 12f);
        // Рукоятка
        var handle = Cube(new Vector3(0f, 0.14f, 0.03f), new Vector3(0.045f, 0.38f, 0.045f), wood, _hammer);
        handle.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        // Головка молотка: боёк + носок
        var head = Cube(new Vector3(0.01f, 0.34f, 0.06f), new Vector3(0.065f, 0.085f, 0.16f), steel, _hammer);
        head.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        var face = Cube(new Vector3(0.01f, 0.34f, 0.17f), new Vector3(0.085f, 0.10f, 0.03f), steelDark, _hammer);
        face.transform.localRotation = Quaternion.Euler(-8f, 0f, 4f);
        var claw = Cube(new Vector3(0.01f, 0.36f, -0.06f), new Vector3(0.05f, 0.05f, 0.09f), steelDark, _hammer);
        claw.transform.localRotation = Quaternion.Euler(24f, 0f, 4f);

        _hammer.localPosition = new Vector3(0.40f, -0.42f, 0.78f);
        _hammer.localScale = Vector3.one * 0.82f;
        _hammer.localRotation = Quaternion.Euler(6f, -10f, 0f);
    }

    void AnimateHammer(float dt, bool moving)
    {
        if (_swingT < 1f) _swingT = Mathf.Min(1f, _swingT + dt / 0.30f);
        // Удар в середине анимации
        if (!_swingHitDone && _swingT >= 0.45f)
        {
            _swingHitDone = true;
            if (!_shotMode) HammerHit();
        }
        float t = _swingT;
        // Замах назад-вверх, затем резкий удар вперёд-вниз и возврат
        float swing = t < 0.35f ? -Mathf.Sin(t / 0.35f * Mathf.PI * 0.5f) * 0.55f
                    : t < 0.55f ? Mathf.Lerp(-0.55f, 1f, (t - 0.35f) / 0.20f)
                    : Mathf.Lerp(1f, 0f, (t - 0.55f) / 0.45f);
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.012f : Mathf.Sin(Time.time * 1.6f) * 0.004f;
        _hammer.localPosition = new Vector3(0.40f, -0.42f + bob - swing * 0.05f, 0.78f + swing * 0.16f);
        _hammer.localRotation = Quaternion.Euler(6f + swing * 62f, -10f - swing * 8f, swing * 10f);
    }

    // Удар молотком. Цель ищем по самим вокселям вдоль луча прицела, а не по
    // невидимому хитбоксу: хитбокс шире тела, и точка на нём оказывалась
    // дальше радиуса отлома от настоящих вокселей (ноги, бока, стена, ящики
    // не ломались вовсе). Теперь отламывается воксель, в который целишься.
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
            // Земля перед целью блокирует удар.
            if (Physics.Raycast(origin, dir, out var block, bestT - 0.12f)
                && block.collider.gameObject.name != "hitbox")
                return;
            Chip(best.position, ChipRadius);
            return;
        }
        // Прицел между вокселями, но хитбокс задет: ломаем ближайший воксель.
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
            if (nearest != null) Chip(nearest.position, ChipRadius);
        }
    }

    // Отломить воксели в небольшом радиусе: они получают физику и падают.
    // Если в радиусе пусто — гарантированно отламываем ближайший воксель.
    public void Chip(Vector3 point, float radius)
    {
        if (Detach(point, radius, 0.7f) > 0) return;
        Transform nearest = null;
        float nd = radius + 0.35f;
        foreach (var tr in _voxels)
        {
            if (tr == null) continue;
            float d = Vector3.Distance(tr.position, point);
            if (d < nd) { nd = d; nearest = tr; }
        }
        if (nearest != null) Detach(nearest.position, 0.01f, 0.7f);
    }

    public void Explode(Vector3 center, float radius, float force)
    {
        Detach(center, radius, force);
    }

    int Detach(Vector3 center, float radius, float force)
    {
        int count = 0;
        float r2 = radius * radius;
        for (int i = _voxels.Count - 1; i >= 0; i--)
        {
            var tr = _voxels[i];
            if (tr == null) { _voxels.RemoveAt(i); continue; }
            Vector3 p = tr.position;
            Vector3 dir = p - center;
            if (dir.sqrMagnitude > r2) continue;
            _voxels.RemoveAt(i);
            count++;
            var go = tr.gameObject;
            go.transform.SetParent(null, true);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 0.4f;
            float falloff = 1f - Mathf.Clamp01(dir.magnitude / radius);
            rb.AddForce((dir.normalized + Vector3.up * 0.45f) * force * (0.3f + falloff),
                ForceMode.Impulse);
            rb.AddTorque(Random.insideUnitSphere * 5f, ForceMode.Impulse);
            Destroy(go, Random.Range(7f, 11f));
        }
        return count;
    }

    void ApplyCamera(float bob)
    {
        _cam.transform.position = _playerPos + Vector3.up * (EyeHeight + bob);
        _cam.transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
    }

    void Update()
    {
        float dt = Time.deltaTime;
        _swingCooldown -= dt;

        if (!_shotMode)
        {
            // Захват курсора как в Teardown: клик — захватить, Esc — отпустить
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

            // Движение от первого лица: WASD + прыжок, Shift — бег
            var input = new Vector3(Input.GetAxisRaw("Horizontal"), 0f, Input.GetAxisRaw("Vertical"));
            float speed = Input.GetKey(KeyCode.LeftShift) ? 7.5f : 4.2f;
            var fwd = Quaternion.Euler(0f, _yaw, 0f) * Vector3.forward;
            var right = Quaternion.Euler(0f, _yaw, 0f) * Vector3.right;
            var wish = (right * input.x + fwd * input.z);
            if (wish.sqrMagnitude > 1f) wish.Normalize();
            _playerPos += wish * speed * dt;
            _playerPos.x = Mathf.Clamp(_playerPos.x, -9.5f, 9.5f);
            _playerPos.z = Mathf.Clamp(_playerPos.z, -9.5f, 9.5f);

            if (_grounded && Input.GetKeyDown(KeyCode.Space)) { _velY = 4.6f; _grounded = false; }
            _velY -= 12f * dt;
            _playerPos.y += _velY * dt;
            if (_playerPos.y <= 0f) { _playerPos.y = 0f; _velY = 0f; _grounded = true; }

            // Молоток: держать ЛКМ — бить повторно
            if (_locked && Input.GetMouseButton(0) && _swingT >= 1f && _swingCooldown <= 0f)
            {
                _swingT = 0f;
                _swingHitDone = false;
                _swingCooldown = 0.34f;
            }
            if (Input.GetKeyDown(KeyCode.G) && Physics.Raycast(_cam.transform.position,
                    _cam.transform.forward, out var hit2, 60f))
                Explode(hit2.point, 2.6f, 13f);
            if (Input.GetKeyDown(KeyCode.R))
            {
                _voxels.RemoveAll(t => t == null);
                BuildWorld();
                SpawnHumans();
                BuildHammer();
            }
            _bobPhase += wish * dt;
        }

        bool moving = !_shotMode && _grounded &&
            (Mathf.Abs(Input.GetAxisRaw("Horizontal")) + Mathf.Abs(Input.GetAxisRaw("Vertical")) > 0f);
        float bob = moving ? Mathf.Sin(Time.time * 9f) * 0.03f : 0f;
        ApplyCamera(bob);
        AnimateHammer(dt, moving);
    }

    void OnGUI()
    {
        if (_shotMode) return;
        // Прицел
        GUI.Label(new Rect(Screen.width / 2f - 4f, Screen.height / 2f - 11f, 20f, 20f), "+");
        GUI.Label(new Rect(12, 10, 1000, 60), _locked
            ? "VoxelHuman — ЛКМ: молоток (отламывает понемногу), G: взрыв, R: заново, WASD: движение, Space: прыжок, Shift: бег, Esc: курсор"
            : "VoxelHuman — кликни, чтобы захватить мышь и играть");
    }
}
