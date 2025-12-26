/*using UnityEngine;
using MonoBrick;
using MonoBrick.NXT;
using System;
using System.Threading.Tasks;

public class NXT_Controller : MonoBehaviour
{
    public static NXT_Controller Instance;

    [Header("Bluetooth Settings")]
    public string comPort = "COM8";  // Must match Windows outgoing BT COM port

    private Bluetooth<Command, Reply> bluetooth;
    private McNXTBrick<Sensor, Sensor, Sensor, Sensor> brick;

    public bool IsConnected { get; private set; } = false;


    void Awake()
    {
        if (Instance == null) Instance = this;
        else Destroy(gameObject);

        DontDestroyOnLoad(gameObject);
    }


    async void Start()
    {
        Debug.Log($"[NXT] Connecting via Bluetooth on {comPort}...");

        try
        {
            // Same Bluetooth method as console version
            bluetooth = new Bluetooth<Command, Reply>(comPort);

            await Task.Run(() => bluetooth.Open());
            Debug.Log("[NXT] Bluetooth Connected!");

            // Same brick type as console version
            brick = new McNXTBrick<Sensor, Sensor, Sensor, Sensor>(bluetooth);

            IsConnected = true;
            Debug.Log("[NXT] Brick Ready! Motors Available.");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] CONNECTION FAILED: " + ex.Message);
        }
    }


    // -------------------------------------------------------------------
    // CONTINUOUS DIRECT MOTOR CONTROL (Same behavior as Console program)
    // -------------------------------------------------------------------
    public void Move(sbyte leftPower, sbyte rightPower, int ignoredDegrees)
    {
        if (!IsConnected)
        {
            Debug.LogWarning("[NXT] Move() ignored → Not connected yet.");
            return;
        }

        try
        {
            brick.MotorB.On(leftPower);
            brick.MotorC.On(rightPower);

            Debug.Log($"[NXT] Motor Command → B:{leftPower}  C:{rightPower}");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] Move() ERROR: " + ex.Message);
        }
    }


    public void Stop()
    {
        if (!IsConnected) return;

        try
        {
            brick.MotorB.Off();
            brick.MotorC.Off();
            Debug.Log("[NXT] STOP");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] Stop() ERROR: " + ex.Message);
        }
    }


    private void OnApplicationQuit()
    {
        Stop();

        try
        {
            bluetooth?.Close();
            Debug.Log("[NXT] Bluetooth Disconnected.");
        }
        catch { }
    }
}*/


using UnityEngine;
using MonoBrick;
using MonoBrick.NXT;
using System;
using System.Threading.Tasks;

public class NXT_Controller : MonoBehaviour
{
    public static NXT_Controller Instance;

    [Header("Bluetooth Settings")]
    public string comPort = "COM8";

    private Bluetooth<Command, Reply> bluetooth;
    private McNXTBrick<Sensor, Sensor, Sensor, Sensor> brick;

    public bool IsConnected { get; private set; } = false;

    private sbyte lastLeftPower = 0;
    private sbyte lastRightPower = 0;

    private const int deadZone = 3; // prevents tiny jitter oscillation

    void Awake()
    {
        if (Instance == null) Instance = this;
        else Destroy(gameObject);

        DontDestroyOnLoad(gameObject);
    }

    async void Start()
    {
        Debug.Log($"[NXT] Connecting via Bluetooth on {comPort}...");

        try
        {
            bluetooth = new Bluetooth<Command, Reply>(comPort);
            await Task.Run(() => bluetooth.Open());
            Debug.Log("[NXT] Bluetooth Connected!");

            brick = new McNXTBrick<Sensor, Sensor, Sensor, Sensor>(bluetooth);

            IsConnected = true;
            Debug.Log("[NXT] Brick Ready!");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] CONNECTION FAILED: " + ex.Message);
        }
    }

        
    // ================================================================
    //  CONTINUOUS DIFFERENTIAL DRIVE CONTROL
    // ================================================================
    public void MoveContinuous(sbyte leftPower, sbyte rightPower)
    {
        if (!IsConnected)
        {
            Debug.LogWarning("[NXT] MoveContinuous() ignored → Not connected.");
            return;
        }

        // Apply dead zone
        if (Mathf.Abs(leftPower) < deadZone) leftPower = 0;
        if (Mathf.Abs(rightPower) < deadZone) rightPower = 0;

        // Skip command if unchanged (reduces Bluetooth spam & lag)
        if (leftPower == lastLeftPower && rightPower == lastRightPower)
            return;

        lastLeftPower = leftPower;
        lastRightPower = rightPower;

        try
        {
            brick.MotorB.On(leftPower);
            brick.MotorC.On(rightPower);

            Debug.Log($"[NXT] DRIVE → Left:{leftPower}  Right:{rightPower}");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] MoveContinuous() ERROR → " + ex.Message);
        }
    }

    public void Stop()
    {
        if (!IsConnected) return;

        lastLeftPower = 0;
        lastRightPower = 0;

        try
        {
            brick.MotorB.Brake();
            brick.MotorC.Brake();
            Debug.Log("[NXT] STOP + BRAKE");
        }
        catch (Exception ex)
        {
            Debug.LogError("[NXT] Stop() ERROR → " + ex.Message);
        }
    }


    private void OnApplicationQuit()
    {
        Stop();
        try
        {
            bluetooth?.Close();
            Debug.Log("[NXT] Disconnected cleanly.");
        }
        catch { }
    }
}

