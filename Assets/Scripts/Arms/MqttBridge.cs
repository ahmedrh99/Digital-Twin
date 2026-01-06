using UnityEngine;
using uPLibrary.Networking.M2Mqtt;
using uPLibrary.Networking.M2Mqtt.Messages;
using System.Text;

public class MqttBridge : MonoBehaviour
{
    private MqttClient client;

    [Header("MQTT Broker Settings")]
    public string brokerAddress = "127.0.0.1";
    public int brokerPort = 1884;

    [Header("MQTT Topics")]
    public string topicStateIn = "wlkata/joint_states";   // robot → Unity
    public string topicCmdOut  = "unity/joint_commands";  // Unity → robot

    [Header("MQTT Mode Topics")]
    public string topicMode = "unity/mode_left";

    public int CurrentMode { get; private set; } = 2; // default Mode 1

    [System.Serializable]
    public class ModeMessage
    {
        public int mode; // the mode number sent via MQTT
    }




    [Header("Robot Reference")]
    public JpointCommands robot;

    // Thread-safe buffer
    private float[] _latestPose;
    private int _latestPump = 0; //new
    private string _latestColor = null; //new
    private readonly object _poseLock = new object();

    public int PumpPWM => _latestPump;       // allow other scripts to read
    public string DetectedColor => _latestColor;

    void Start()
    {
        client = new MqttClient(brokerAddress, brokerPort, false, null, null, MqttSslProtocols.None);
        client.MqttMsgPublishReceived += Client_MqttMsgPublishReceived;
        string clientId = System.Guid.NewGuid().ToString();
        client.Connect(clientId);
        //client.Subscribe(new[] { topicStateIn }, new[] { MqttMsgBase.QOS_LEVEL_AT_LEAST_ONCE });

        // Subscribe both joint state and mode topics
      
        client.Subscribe(
            new[] { topicStateIn, topicMode },
            new[] { MqttMsgBase.QOS_LEVEL_AT_LEAST_ONCE, MqttMsgBase.QOS_LEVEL_AT_LEAST_ONCE }
        );


    }

    // MQTT callback (background thread) → parse & store only
    void Client_MqttMsgPublishReceived(object sender, MqttMsgPublishEventArgs e)
    {
        var payload = Encoding.UTF8.GetString(e.Message);
        try
        {



            if (e.Topic == topicMode)
            {
                var modeMsg = JsonUtility.FromJson<ModeMessage>(payload);
                if (modeMsg != null)
                {
                    CurrentMode = modeMsg.mode;
                    robot.SetMode(CurrentMode); // update robot behavior immediately
                    Debug.Log("[MQTT] Mode updated: " + CurrentMode);
                }
                return; // skip joint parsing
            }


            var data = JsonUtility.FromJson<JointData>(payload);
            if (data?.joints != null && data.joints.Length >= 6)
            {
                var copy = new float[6];
                for (int i = 0; i < 6; i++) copy[i] = data.joints[i];
                lock (_poseLock) _latestPose = copy;
            }
        }
        catch { /* ignore */ }
    }

    // Main thread → safe to touch Unity objects
    void Update()
    {
        float[] pose = null;
        lock (_poseLock)
        {
            if (_latestPose != null)
            {
                pose = _latestPose;
                _latestPose = null; // apply once (optional)
            }
        }
        if (pose != null) robot.SetJointAnglesDeg(pose, 60f);
    }

    public void PublishCommand(float[] joints, float speedDps = 90f)
    {
        var data = new JointData { joints = joints, speed_dps = speedDps, stamp = (long)System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        client.Publish(topicCmdOut, Encoding.UTF8.GetBytes(JsonUtility.ToJson(data)), 1, false);
    }
    

    public void PublishCommandExtended(float[] joints, int pump, float speedDps = 90f)
    {
        var data = new JointData
        {
            joints = joints,
            pump = pump,   // <--- NEW
            speed_dps = speedDps,
            stamp = (long)System.DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        string json = JsonUtility.ToJson(data);
        //Debug.Log("[MQTT → Robot] CMD: " + json);

        client.Publish(topicCmdOut,
            Encoding.UTF8.GetBytes(JsonUtility.ToJson(data)),
            1, false);
    }

    void OnDestroy()
    {
        try { if (client != null && client.IsConnected) client.Disconnect(); } catch {}
    }

    [System.Serializable]
    public class JointData { public float[] joints;
                             public int pump;  // <-- New field
                             public float speed_dps; 
                             public long stamp; 
    
    }
}
