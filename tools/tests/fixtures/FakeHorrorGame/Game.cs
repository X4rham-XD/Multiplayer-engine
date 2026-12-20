using UnityEngine;

public class PlayerController : MonoBehaviour
{
    public float speed = 4f;
    void Update() { }
    public void TakeDamage(float amount) { }
    public void Die() { }
}

public class Door : MonoBehaviour
{
    public bool locked;
    public void Open() { }
    public void Close() { }
    public void Unlock(string keyId) { }
}

namespace Horror.AI
{
    public abstract class EnemyBase : MonoBehaviour
    {
        protected virtual void Update() { }
    }

    public class StalkerAI : EnemyBase
    {
        protected override void Update() { }
        void FixedUpdate() { }
        public void StartChase(Transform target) { }
        public void Attack() { }
    }
}

public class Flashlight : MonoBehaviour
{
    public void Toggle() { }
}

public class SaveManager : MonoBehaviour
{
    public void SaveGame() { }
    public void LoadCheckpoint(int id) { }
}

public class Cutscene_Intro : MonoBehaviour
{
    public void Play() { }
}

public static class MathUtil
{
    public static float Remap(float v) => v;
}
