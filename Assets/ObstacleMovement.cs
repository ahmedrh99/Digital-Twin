using UnityEngine;

public class CubeMover : MonoBehaviour
{
    public float speed = 2f;      // Movement speed
    public float distance = 3f;   // How far to move left/right from the start point

    private Vector3 startPos;

    void Start()
    {
        // Record the starting position
        startPos = transform.position;
    }

    void Update()
    {
        // Move back and forth using a sine wave
        float xOffset = Mathf.Sin(Time.time * speed) * distance;
        transform.position = new Vector3(startPos.x + xOffset, startPos.y, startPos.z);
    }
}
