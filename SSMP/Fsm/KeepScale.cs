using UnityEngine;

namespace SSMP.Fsm;

/// <summary>
/// MonoBehaviour that adjusts the scale of an object to prevent it from being flipped by the parent scale flipping.
/// </summary>
internal class KeepScale : MonoBehaviour {
    private Transform? _parent;
    private bool _sameSign;

    public void Start() {
        _parent = gameObject.transform.parent;
        if (_parent != null) {
            _sameSign = _parent.localScale.x > 0 == gameObject.transform.localScale.x > 0;
        }
    }
    
    public void Update() {
        if (_parent == null) {
            return;
        }

        var localScale = gameObject.transform.localScale;
        if (_parent.localScale.x > 0 != localScale.x > 0 == _sameSign) {
            localScale.x *= -1;
            gameObject.transform.localScale = localScale;
        }
    }
}
