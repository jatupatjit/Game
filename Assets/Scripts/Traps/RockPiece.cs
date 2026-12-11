using UnityEngine;

namespace CoopGame.Traps
{
    /// <summary>A falling chunk of a <see cref="CrumblingClimbRock"/>: visual only, falls, spins, shrinks, then is gone.</summary>
    public sealed class RockPiece : MonoBehaviour
    {
        private Vector3 _velocity, _spin, _scale;
        private float _life, _age;

        public void Launch(Vector3 velocity, Vector3 spinDegreesPerSecond, float seconds)
        {
            _velocity = velocity;
            _spin = spinDegreesPerSecond;
            _life = Mathf.Max(.1f, seconds);
            _scale = transform.localScale;
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            _age += dt;
            _velocity += Physics.gravity * dt;
            transform.position += _velocity * dt;
            transform.Rotate(_spin * dt, Space.World);
            float t = _age / _life;
            transform.localScale = _scale * (1f - t * t);
            if (_age >= _life) Destroy(gameObject);
        }
    }
}
