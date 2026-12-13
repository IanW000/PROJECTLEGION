using ProjectLegion.Gameplay;
using UnityEngine;

namespace ProjectLegion.Game
{
    [RequireComponent(typeof(RtsMoveCommandInput))]
    public sealed class MovePulse : MonoBehaviour
    {
        [SerializeField] private Transform _marker;
        private const float Duration = 0.72f;
        private float _remaining;

        private void OnEnable() => GetComponent<RtsMoveCommandInput>().MoveSubmitted += Show;

        private void OnDisable()
        {
            GetComponent<RtsMoveCommandInput>().MoveSubmitted -= Show;
            if (_marker) _marker.gameObject.SetActive(false);
        }

        private void Show(Vector3 destination)
        {
            _marker.rotation = BasinSurface.Tilt(destination);
            _marker.position = destination + Vector3.up * 0.05f;
            _marker.gameObject.SetActive(true);
            _remaining = Duration;
            Update();
        }

        private void Update()
        {
            if (_remaining <= 0f) return;
            _remaining -= Time.deltaTime;
            _marker.localScale = Vector3.one * (0.35f + Mathf.Max(0f, _remaining) * 1.6f);
            if (_remaining <= 0f) _marker.gameObject.SetActive(false);
        }
    }
}