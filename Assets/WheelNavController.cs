using UnityEngine;
using UnityEngine.AI;

public class WheelNavController : MonoBehaviour
{
    [Header("Wheel Setup")]
    public WheelCollider leftWheel;
    public WheelCollider rightWheel;

    [Header("Navigation")]
    public NavMeshAgent agent;
    public Rigidbody rb;
    public Camera cam;

    [Header("Movement Settings")]
    public float maxTorque = 3f; // Much lower!
    public float turnStrength = 1f;
    public float speedSmoothing = 6f;
    public float rotationSmoothing = 7f;
    public float stopDistance = 0.25f;

    private bool hasDestination = false;
    private float currentMotorPower = 0f;
    private float currentTurnPower = 0f;

    void Start()
    {
        agent.updatePosition = false;
        agent.updateRotation = false;
        agent.isStopped = true; // Prevent instant move!
        StopWheels();
        rb.linearVelocity = Vector3.zero;
        rb.angularVelocity = Vector3.zero;
    }

    void Update()
    {
        if (Input.GetMouseButtonDown(0))
        {
            Ray ray = cam.ScreenPointToRay(Input.mousePosition);
            if (Physics.Raycast(ray, out RaycastHit hit))
            {
                agent.isStopped = false;
                agent.SetDestination(hit.point);
                hasDestination = true;
            }
        }
    }

    void FixedUpdate()
    {
        if (!hasDestination)
        {
            HardStop();
            return;
        }

        if (agent.pathPending)
            return;

        float distance = agent.remainingDistance;

        if (distance <= stopDistance)
        {
            HardStop();
            hasDestination = false;
            agent.isStopped = true;
            return;
        }

        Vector3 targetDir = agent.steeringTarget - transform.position;
        targetDir.y = 0f;

        if (targetDir.sqrMagnitude < 0.001f)
        {
            HardStop();
            return;
        }

        targetDir.Normalize();

        float turnAngle = Vector3.SignedAngle(transform.forward, targetDir, Vector3.up);

        // Only turn a little bit each frame depending on distance
        float distanceFactor = Mathf.Clamp01(agent.remainingDistance / 1.0f);

        // Smoothly taper turn intensity
        float targetTurn = Mathf.Clamp(turnAngle / 90f, -0.4f, 0.4f);

        // Reduce turn more the closer we are to target
        targetTurn *= distanceFactor;


        currentTurnPower = Mathf.Lerp(currentTurnPower, targetTurn, rotationSmoothing * Time.fixedDeltaTime);

        float targetSpeed = Mathf.Clamp01(1f - Mathf.Abs(currentTurnPower));
        currentMotorPower = Mathf.Lerp(currentMotorPower, targetSpeed, speedSmoothing * Time.fixedDeltaTime);

        float left = maxTorque * (currentMotorPower - currentTurnPower * turnStrength);
        float right = maxTorque * (currentMotorPower + currentTurnPower * turnStrength);

        ApplyTorque(left, right);

        agent.nextPosition = rb.position;
    }

    void ApplyTorque(float left, float right)
    {
        leftWheel.motorTorque = left;
        rightWheel.motorTorque = right;
    }

    void HardStop()
    {
        currentMotorPower = 0f;
        currentTurnPower = 0f;
        StopWheels();

        rb.linearVelocity = Vector3.zero;
        rb.angularVelocity = Vector3.zero;
    }

    void StopWheels()
    {
        leftWheel.motorTorque = 0f;
        rightWheel.motorTorque = 0f;
    }
}
