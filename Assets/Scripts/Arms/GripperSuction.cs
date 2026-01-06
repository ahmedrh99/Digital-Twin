using UnityEngine;

public class GripperSuction : MonoBehaviour
{
    public Transform attachPoint;

    private Rigidbody heldObjectRb;
    private Quaternion initialLocalRotation;
    private Vector3 initialLocalPosition;

    public void SetPump(int pumpState)
    {
        if (pumpState == 1)
            TryAttach();
        else
            ReleaseCube();
    }

    private void TryAttach()
    {
        if (heldObjectRb != null) return;

        Collider[] hits = Physics.OverlapSphere(attachPoint.position, 0.02f);
        foreach (var hit in hits)
        {
            if (!hit.CompareTag("Cube")) continue;

            heldObjectRb = hit.attachedRigidbody;
            if (heldObjectRb == null) return;

            // Stop physics BEFORE parenting
            heldObjectRb.isKinematic = true;
            heldObjectRb.useGravity = false;

            // Calculate relative offset before parenting
            initialLocalRotation = Quaternion.Inverse(attachPoint.rotation) * hit.transform.rotation;
            initialLocalPosition = attachPoint.InverseTransformPoint(hit.transform.position);

            // Parent to gripper
            hit.transform.SetParent(attachPoint);

            //Debug.Log(" Cube Attached!");
            return;
        }
    }

    void LateUpdate()
    {
        if (heldObjectRb != null)
        {
            // Maintain relative orientation & position
            heldObjectRb.transform.localPosition = initialLocalPosition;
            heldObjectRb.transform.localRotation = initialLocalRotation;
        }
    }

    void ReleaseCube()
    {
        if (heldObjectRb == null) return;

        Transform cube = heldObjectRb.transform;

        cube.SetParent(null);
        heldObjectRb.isKinematic = false;
        heldObjectRb.useGravity = true;

        heldObjectRb = null;

        //Debug.Log(" Cube Released");
    }
}
