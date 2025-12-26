using UnityEngine;
using MonoBrick;
using MonoBrick.NXT;
using System;
using System.Text.RegularExpressions;

public class NXT_BT_DriveController : MonoBehaviour
{
    public static NXT_BT_DriveController Instance;

    // ---------------- BLUETOOTH ----------------
    [Header("Bluetooth")]
    public string comPort = "COM8";

    private Bluetooth<Command, Reply> bluetooth;
    private McNXTBrick<Sensor, Sensor, Sensor, Sensor> brick;
    private Sonar sonar;

    public bool IsConnected { get; private set; } = false;

    // ---------------- ULTRASONIC SAFETY ----------------
    [Header("Ultrasonic Safety")]
    public float stopDistanceCm = 15f;
    public float resumeDistanceCm = 35f;
    public float sonarPollInterval = 30f;

    private bool obstacleTooClose = false;
    public bool ObstacleTooClose => obstacleTooClose;
    private float nextSonarTime = 0f;

    // ---------------- MOTOR STATE ----------------
    private sbyte lastLeft = 0;
    private sbyte lastRight = 0;
    private const int deadZone = 3;

    // ---------------- ROBOT GEOMETRY ----------------
    [Header("Robot Geometry")]
    public float trackWidth = 0.12f;
    public float wheelDiameter = 0.056f;

    // ---------------- ROTATION PD ----------------
    [Header("Rotation PD")]
    public float kp = 0.8f;
    public float ki = 0.0f;
    public float kd = 0.2f;
    public float maxRotatePower = 0.25f;
    public float angleToleranceDeg = 2f;

    private bool rotating = false;
    public bool IsRotating => rotating;

    private float targetAngleDeg;
    private float integral;
    private float lastError;

    private int leftTacho0;
    private int rightTacho0;

    // ---------------- UNITY ----------------
    void Awake()
    {
        if (Instance == null) Instance = this;
        else Destroy(gameObject);

        DontDestroyOnLoad(gameObject);
    }

    async void Start()
    {
        try
        {
            bluetooth = new Bluetooth<Command, Reply>(comPort);
            await System.Threading.Tasks.Task.Run(() => bluetooth.Open());

            brick = new McNXTBrick<Sensor, Sensor, Sensor, Sensor>(bluetooth);
            sonar = new Sonar(SonarMode.Centimeter);
            brick.Sensor1 = sonar;

            await System.Threading.Tasks.Task.Delay(300);
            IsConnected = true;
            Debug.Log("[NXT] Connected");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] Connection failed: " + ex.Message);
        }
    }

    void Update()
    {
        if (!IsConnected) return;
        
        if (Time.time >= nextSonarTime)
        {
            nextSonarTime = Time.time + sonarPollInterval;
            CheckSonar();
        }
        
        if (rotating)
            RunRotationPD();
    }

    // ---------------- SONAR ----------------
    void CheckSonar()
    {
        try
        {
            string raw = sonar.ReadAsString();
            string digits = Regex.Match(raw, @"\d+").Value;

            if (!int.TryParse(digits, out int d)) return;
            if (d == 0 || d == 255) return;

            if (!obstacleTooClose && d < stopDistanceCm)
            {
                obstacleTooClose = true;
                StopMotors();
                Debug.Log("[SONAR] STOP");
            }
            else if (obstacleTooClose && d > resumeDistanceCm)
            {
                obstacleTooClose = false;
                Debug.Log("[SONAR] CLEAR");
            }
        }
        catch { }
    }

    // ---------------- PUBLIC API ----------------

    public void SendWheelPower(float leftNorm, float rightNorm)
    {
        if (!IsConnected || obstacleTooClose || rotating)
            return;

        sbyte l = (sbyte)Mathf.RoundToInt(Mathf.Clamp(leftNorm, -1, 1) * 70);
        sbyte r = (sbyte)Mathf.RoundToInt(Mathf.Clamp(rightNorm, -1, 1) * 70);

        SendInternal(l, r);
    }

    public void StartEncoderRotate(float angleDeg)
    {
        if (!IsConnected || obstacleTooClose || rotating)
            return;

        targetAngleDeg = angleDeg;
        integral = 0f;
        lastError = 0f;

        leftTacho0 = brick.MotorB.GetTachoCount();
        rightTacho0 = brick.MotorC.GetTachoCount();

        rotating = true;
    }

    public void StopMotors()
    {
        rotating = false;
        lastLeft = 0;
        lastRight = 0;

        try
        {
            brick.MotorB.Brake();
            brick.MotorC.Brake();
        }
        catch { }
    }

    // ---------------- INTERNAL ----------------
    void SendInternal(sbyte l, sbyte r)
    {
        if (Mathf.Abs(l) < deadZone) l = 0;
        if (Mathf.Abs(r) < deadZone) r = 0;

        if (l == lastLeft && r == lastRight) return;

        lastLeft = l;
        lastRight = r;

        try
        {
            brick.MotorB.On(l);
            brick.MotorC.On(r);
        }
        catch { }
    }

    void RunRotationPD()
    {
        int l = brick.MotorB.GetTachoCount();
        int r = brick.MotorC.GetTachoCount();

        float dl = (l - leftTacho0) / 360f * Mathf.PI * wheelDiameter;
        float dr = (r - rightTacho0) / 360f * Mathf.PI * wheelDiameter;

        float headingDeg = (dr - dl) / trackWidth * Mathf.Rad2Deg;
        float error = targetAngleDeg - headingDeg;

        if (Mathf.Abs(error) < angleToleranceDeg)
        {
            StopMotors();
            return;
        }

        float dt = Mathf.Max(Time.deltaTime, 0.02f);
        integral += error * dt;
        float deriv = (error - lastError) / dt;
        lastError = error;

        float cmd = kp * error + ki * integral + kd * deriv;
        float norm = Mathf.Clamp(cmd / 180f, -1, 1) * maxRotatePower;

        SendInternal(
            (sbyte)Mathf.RoundToInt(-norm * 100),
            (sbyte)Mathf.RoundToInt(norm * 100)
        );
    }

    void OnApplicationQuit()
    {
        StopMotors();
        try { bluetooth?.Close(); } catch { }
    }
}

