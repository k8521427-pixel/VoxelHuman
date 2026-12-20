using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// VoxelHuman — прототип в стиле Teardown: воксельные люди разрушаются на кубики.
// Вся сцена строится кодом, сцена-пустышка достаточна.
public class VoxelHumanGame : MonoBehaviour
{
    static readonly Dictionary<Color, Material> Mats = new Dictionary<Color, Material>();
    static Mesh _cube;
    readonly List<GameObject> _humans = new List<GameObject>();
    Camera _cam;
    float _yaw = 180f, _pitch = -6f;
    bool _shotMode;
    int _destroyed;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (FindObjectOfType<VoxelHumanGame>() == null)
            new GameObject("VoxelHumanGame").AddComponent<VoxelHumanGame>();
    }

    void Start()
    {
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = 60;
        Application.runInBackground = true;
        BuildWorld();
        SpawnHumans();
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
                    System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 2f;
                StartCoroutine(Shot(delay, args[i + 2]));
            }
        }
    }

    IEnumerator Shot(float delay, string path)
    {
        yield return new WaitForSeconds(0.6f);
        Explode(new Vector3(0f, 1.1f, 0f), 1.5f, 7f); // кадр с разлетающимися вокселями
        yield return new WaitForSeconds(delay);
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
            m.SetFloat("_Glossiness", 0.08f);
            m.enableInstancing = true;
            Mats[c] = m;
        }
        return m;
    }

    static GameObject Cube(Vector3 pos, Vector3 scale, Color color, Transform parent, bool collider = true)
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
        if (collider) go.AddComponent<BoxCollider>();
        return go;
    }

    void BuildWorld()
    {
        RenderSettings.ambientLight = new Color(0.34f, 0.36f, 0.40f);
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.intensity = 1.0f;
        sun.shadows = LightShadows.Soft;
        sun.transform.rotation = Quaternion.Euler(52f, -35f, 0f);

        _cam = Camera.main;
        if (_cam == null) _cam = new GameObject("Camera").AddComponent<Camera>();
        _cam.tag = "MainCamera";
        _cam.backgroundColor = new Color(0.62f, 0.76f, 0.92f);
        _cam.clearFlags = CameraClearFlags.SolidColor;
        _cam.transform.position = new Vector3(0f, 2.2f, 8.4f);
        _cam.transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);

        var world = new GameObject("World").transform;
        // Земля-плитка в духе Teardown
        for (int x = -10; x < 10; x++)
        for (int z = -10; z < 10; z++)
        {
            var c = ((x + z) & 1) == 0 ? new Color(0.30f, 0.36f, 0.28f) : new Color(0.26f, 0.32f, 0.24f);
            Cube(new Vector3(x + 0.5f, -0.25f, z + 0.5f), new Vector3(1f, 0.5f, 1f), c, world);
        }
        // Ящики и стена для разрушения
        var wood = new Color(0.62f, 0.45f, 0.28f);
        for (int i = 0; i < 3; i++)
            for (int j = 0; j <= i; j++)
                VoxelBlock(world, new Vector3(-4.8f + i * 0.62f, 0.31f + j * 0.62f, -1.5f), 0.6f, wood);
        var brick = new Color(0.62f, 0.30f, 0.24f);
        for (int x = 0; x < 8; x++)
        for (int y = 0; y < 5; y++)
            VoxelBlock(world, new Vector3(3.6f + x * 0.42f, 0.21f + y * 0.42f, -2.4f), 0.4f,
                Color.Lerp(brick, Color.white, Random.Range(0f, 0.12f)));
    }

    // Разрушаемый блок: при взрыве получает физику
    static void VoxelBlock(Transform parent, Vector3 pos, float size, Color color)
    {
        var go = Cube(pos, Vector3.one * size, color, parent);
        go.AddComponent<VoxelMarker>();
    }

    void SpawnHumans()
    {
        foreach (var h in _humans) if (h) Destroy(h);
        _humans.Clear();
        // 9 человечков сеткой 3x3, у каждого свои цвета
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

    // Человечек ~1.84 м из мелких вокселей 0.08 м
    GameObject BuildHuman(Vector3 at, Color shirt, Color pants, Color hair)
    {
        var root = new GameObject("VoxelHuman");
        root.transform.position = at;
        var skin = new Color(0.96f, 0.76f, 0.60f);
        const float v = 0.08f;
        void Box(int x0, int x1, int y0, int y1, int z0, int z1, Color c)
        {
            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            for (int z = z0; z <= z1; z++)
            {
                // Полностью внутренние воксели не видны — пропускаем ради производительности
                bool shell = x == x0 || x == x1 || y == y0 || y == y1 || z == z0 || z == z1;
                if (!shell) continue;
                // Оттенок квантуем в 4 ступени, чтобы материалы делились и работал инстансинг
                float shade = Random.Range(0, 4) * 0.02f;
                VoxelBlock(root.transform, new Vector3(x * v, y * v + v / 2f, z * v),
                    v * 0.96f, Color.Lerp(c, Color.black, shade));
            }
        }
        Box(-3, -1, 0, 9, -1, 1, pants);          // левая нога
        Box(1, 3, 0, 9, -1, 1, pants);            // правая нога
        Box(-3, -1, 0, 0, 2, 2, Color.black);     // ботинки
        Box(1, 3, 0, 0, 2, 2, Color.black);
        Box(-3, 3, 10, 16, -1, 1, shirt);         // торс
        Box(-5, -4, 10, 16, -1, 0, shirt);        // руки
        Box(4, 5, 10, 16, -1, 0, shirt);
        Box(-5, -4, 8, 9, -1, 0, skin);           // кисти
        Box(4, 5, 8, 9, -1, 0, skin);
        Box(-2, 2, 17, 21, -2, 2, skin);          // голова
        Box(-2, 2, 22, 22, -2, 2, hair);          // волосы сверху
        Box(-2, 2, 19, 21, -2, -2, hair);         // волосы сзади
        Box(-1, -1, 19, 19, 2, 2, Color.black);   // глаза
        Box(1, 1, 19, 19, 2, 2, Color.black);
        return root;
    }

    public void Explode(Vector3 center, float radius, float force)
    {
        foreach (var col in Physics.OverlapSphere(center, radius))
        {
            if (col.GetComponent<VoxelMarker>() == null) continue;
            var go = col.gameObject;
            var rb = go.GetComponent<Rigidbody>() ?? go.AddComponent<Rigidbody>();
            rb.mass = 0.4f;
            var dir = (go.transform.position - center);
            float falloff = 1f - Mathf.Clamp01(dir.magnitude / radius);
            rb.AddForce((dir.normalized + Vector3.up * 0.55f) * force * (0.35f + falloff),
                ForceMode.Impulse);
            rb.AddTorque(Random.insideUnitSphere * 6f, ForceMode.Impulse);
            _destroyed++;
            Destroy(go, Random.Range(6f, 10f));
        }
    }

    void Update()
    {
        if (_shotMode) return;
        // Камера: ПКМ — обзор, WASD/QE — движение
        if (Input.GetMouseButton(1))
        {
            _yaw += Input.GetAxis("Mouse X") * 3f;
            _pitch = Mathf.Clamp(_pitch - Input.GetAxis("Mouse Y") * 3f, -80f, 80f);
        }
        _cam.transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
        var move = new Vector3(Input.GetAxisRaw("Horizontal"), 0f, Input.GetAxisRaw("Vertical"));
        float speed = Input.GetKey(KeyCode.LeftShift) ? 10f : 5f;
        _cam.transform.position += _cam.transform.TransformDirection(move) * speed * Time.deltaTime;
        if (Input.GetKey(KeyCode.E)) _cam.transform.position += Vector3.up * speed * Time.deltaTime;
        if (Input.GetKey(KeyCode.Q)) _cam.transform.position -= Vector3.up * speed * Time.deltaTime;

        if (Input.GetMouseButtonDown(0) && Physics.Raycast(_cam.transform.position,
                _cam.transform.forward, out var hit, 60f))
            Explode(hit.point, 1.4f, 9f);
        if (Input.GetKeyDown(KeyCode.G) && Physics.Raycast(_cam.transform.position,
                _cam.transform.forward, out var hit2, 60f))
            Explode(hit2.point, 3.2f, 16f);
        if (Input.GetKeyDown(KeyCode.R)) SpawnHumans();
    }

    void OnGUI()
    {
        if (_shotMode) return;
        GUI.Label(new Rect(12, 10, 900, 60),
            "VoxelHuman — ЛКМ: удар, G: взрыв, R: новые люди, ПКМ+мышь: обзор, WASD/QE: движение, Shift: быстро");
    }
}

public class VoxelMarker : MonoBehaviour { }
