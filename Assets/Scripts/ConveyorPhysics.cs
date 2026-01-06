using UnityEngine;

[RequireComponent(typeof(Collider))]
public class ConveyorPhysics : MonoBehaviour
{
    [Tooltip("Speed of the conveyor (m/s)")]
    public float beltSpeed = 0.2f;

    private void OnCollisionStay(Collision collision)
    {
        Rigidbody rb = collision.rigidbody;
        if (rb == null) return;

        //Debug.Log("Touching: " + collision.gameObject.name); // 

        Vector3 move = transform.right * beltSpeed * Time.deltaTime;
        rb.MovePosition(rb.position + move);
    }
}
