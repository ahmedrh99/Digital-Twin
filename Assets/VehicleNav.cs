/*using UnityEngine;
using UnityEngine.AI;

public class VehicleNav : MonoBehaviour
{
    public NavMeshAgent agent;
    public float moveSpeed = 2f;
    public float turnSpeed = 90f;
    public float arrivalThreshold = 0.5f;
    public float turnThreshold = 5f;

    // EV3/NXT robot parameters
    public float wheelDiameter = 0.056f;
    public float turnRotationFactor = 3.0f; // 90° robot turn = 270° wheel rotation

    void Start()
    {
        agent.updateRotation = false;
        agent.updatePosition = false;
    }

    void Update()
    {
        DriveLikeVehicle();
    }

    void DriveLikeVehicle()
    {
        if (agent.pathPending || agent.remainingDistance < arrivalThreshold)
        {
            NXT_Controller.Instance.Stop();
            return;
        }

        Vector3 target = agent.steeringTarget;
        Vector3 direction = target - transform.position;
        direction.y = 0;
        direction.Normalize();

        Quaternion targetRot = Quaternion.LookRotation(direction);
        float turnAngle = Vector3.SignedAngle(transform.forward, direction, Vector3.up);

        float deltaDist = moveSpeed * Time.deltaTime;
        float wheelCirc = Mathf.PI * wheelDiameter;
        int forwardDegrees = Mathf.RoundToInt((deltaDist / wheelCirc) * 360f);

        string finalCommand = "";

        if (Mathf.Abs(turnAngle) < turnThreshold)
        {
            sbyte power = (sbyte)SpeedToPower(moveSpeed);
            NXT_Controller.Instance.Move(power, power, forwardDegrees);
            finalCommand = $"Move({power}, {power}, {forwardDegrees})";
        }
        else if (turnAngle < 0)
        {
            sbyte power = (sbyte)SpeedToPower(moveSpeed);
            int deg = Mathf.RoundToInt(Mathf.Abs(turnAngle) * turnRotationFactor);
            NXT_Controller.Instance.Move(power, (sbyte)-power, deg);
            finalCommand = $"TurnRight({power}, {-power}, {deg})";
        }
        else
        {
            sbyte power = (sbyte)SpeedToPower(moveSpeed);
            int deg = Mathf.RoundToInt(Mathf.Abs(turnAngle) * turnRotationFactor);
            NXT_Controller.Instance.Move((sbyte)-power, power, deg);
            finalCommand = $"TurnLeft({-power}, {power}, {deg})";
        }
        Debug.Log("CMD: " + finalCommand);

        transform.rotation = Quaternion.RotateTowards(transform.rotation, targetRot, turnSpeed * Time.deltaTime);
        transform.position += transform.forward * moveSpeed * Time.deltaTime;
        agent.nextPosition = transform.position;
    }

    int SpeedToPower(float speed)
    {
        return Mathf.Clamp(Mathf.RoundToInt(speed * 20f), 20, 100);
    }
}*/



using UnityEngine;
using UnityEngine.AI;

public class VehicleNavVelocity : MonoBehaviour
{
    public NavMeshAgent agent;
    public float linearSpeed = 0.5f;          // m/s robot forward velocity
    public float angularGain = 1.5f;           // turning aggressiveness
    public float arrivalThreshold = 0.3f;

    public float wheelDiameter = 0.06f;       // meters
    public float trackWidth = 0.12f;           // meters (distance between wheels)
    private Rigidbody rb;

    void Start()
    {
        agent.updateRotation = false;
        agent.updatePosition = false;
        rb = GetComponent<Rigidbody>();
    }

    void Update()
    {
        DriveDifferential();
    }

    void DriveDifferential()
    {
        if (agent.pathPending || agent.remainingDistance < arrivalThreshold)
        {
            NXT_Controller.Instance.Stop();
            return;
        }

        Vector3 target = agent.steeringTarget;
        Vector3 direction = target - transform.position;
        direction.y = 0;
        direction.Normalize();

        float turnAngle = Vector3.SignedAngle(transform.forward, direction, Vector3.up);

        // ---------- Compute linear & angular velocities ----------
        float v = linearSpeed;
        float omega = Mathf.Deg2Rad * turnAngle * angularGain; // rad/s

        // ---------- Differential drive wheel velocities ----------
        float vLeft = v - (omega * (trackWidth / 2f));
        float vRight = v + (omega * (trackWidth / 2f));

        // ---------- Convert to wheel angular velocity (deg/sec) ----------
        float wheelCirc = Mathf.PI * wheelDiameter;
        float leftDegPerSec = (vLeft / wheelCirc) * 360f;
        float rightDegPerSec = (vRight / wheelCirc) * 360f;

        // ---------- Convert to motor power ----------
        sbyte leftPower = (sbyte)VelocityToPower(leftDegPerSec);
        sbyte rightPower = (sbyte)VelocityToPower(rightDegPerSec);



        Debug.Log(
            $"[NAV DEBUG]\n" +
            $"TurnAngle: {turnAngle:F2}°\n" +
            $"vL: {vLeft:F3} m/s | vR: {vRight:F3} m/s\n" +
            $"degL: {leftDegPerSec:F2}°/s | degR: {rightDegPerSec:F2}°/s\n" +
            $"pL: {leftPower} | pR: {rightPower}"
        );



        NXT_Controller.Instance.MoveContinuous(leftPower, rightPower);

        //---------- Update Unity transform ----------
        transform.rotation = Quaternion.RotateTowards(
            transform.rotation,
            Quaternion.LookRotation(direction),
            Mathf.Abs(turnAngle) * Time.deltaTime * 5f
        );

        transform.position += transform.forward * v * Time.deltaTime* 4f;
        agent.nextPosition = transform.position;
       
    }

    int VelocityToPower(float degPerSec)
    {
        float abs = Mathf.Abs(degPerSec);
        if (abs < 1f) return 0;

        int power = Mathf.Clamp(Mathf.RoundToInt(abs / 14f), 10, 100);
        return degPerSec < 0 ? -power : power;
    }
}



