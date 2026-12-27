using UnityEngine;

public class CameraHeightAdjuster : MonoBehaviour
{
    [Header("Transforms")]
    [SerializeField] private Camera playerCamera;
    [SerializeField] private Transform headBone;
    [SerializeField] private Transform ArmatureParent;
    [SerializeField] private Vector3 playerCameraStartLocalValue;
    [SerializeField] private Vector3 previousPlayerCameraLocalValue;

    [Header("Settings")]
    [SerializeField] private float adjustSpeed;
    [SerializeField] private Vector3 positionOffset;

    [Tooltip(
        "How far the camera may trail sideways behind the head, in the player's own units. The body "
            + "swings round under the head when the player strafes; a camera trailing further than "
            + "this was run over by its own shoulder and saw into the body. Height still eases freely."
    )]
    [SerializeField] private float maxSideLag = 0.06f;

    [Header("Wall Clipping")]
    [Tooltip(
        "The body's own collider. When the head reaches into a wall, the visible body (Armature "
            + "Parent) moves back until the camera clears it, found by a short sideways probe from "
            + "this capsule's centre line, at the camera's height, to the head. Found "
            + "automatically when left empty."
    )]
    [SerializeField] private CapsuleCollider bodyCollider;

    [Tooltip("What the camera may not end up inside. The player's own colliders are skipped automatically.")]
    [SerializeField] private LayerMask clipMask = ~0;

    [Tooltip(
        "Radius of the probe. It must cover the near plane's corners: at a 90 degree field of "
            + "view and a 0.01 near plane they are about 0.02 out."
    )]
    [SerializeField] private float clipRadius = 0.05f;

    [Tooltip("Gap kept between the camera and the wall it stopped at.")]
    [SerializeField] private float clipSkin = 0.02f;

    [Tooltip("How fast the camera follows the head back out once the wall no longer blocks it, in units per second. It always stops at a wall at once.")]
    [SerializeField] private float clipReturnSpeed = 2f;

    private readonly RaycastHit[] hitBuffer = new RaycastHit[8];

    // How far a wall currently holds the body back, carried between frames so a probe flickering
    // along an edge eases back out instead of snapping. Kept as the push-back, not as the distance
    // the head may reach: that distance changes with every step, and easing it read each change
    // as a wall clearing and shook the whole body while walking in the open.
    private float heldBack;

    // How far Follow moved the camera on from where AdjustHeight had put it, in its parent's space.
    private Vector3 followed;

    // ArmatureParent's own local x/z. The body shift is applied on top of it every frame, from
    // scratch, so it can never accumulate.
    private Vector2 armatureRestLocalXZ;

    private void Start()
    {
        playerCameraStartLocalValue = playerCamera.transform.localPosition;
        previousPlayerCameraLocalValue = playerCameraStartLocalValue;
        if (ArmatureParent != null)
            armatureRestLocalXZ = new Vector2(ArmatureParent.localPosition.x, ArmatureParent.localPosition.z);
    }
    public void AdjustHeight()
    {
        // The easing below carries on from its own last place, not from where the head went after.
        playerCamera.transform.localPosition -= followed;
        followed = Vector3.zero;

        // Undo last frame's body shift first, so the head below is where the animation puts it.
        // Measuring from the shifted head would make the shift feed back into itself.
        SetBodyShift(Vector3.zero);

        // Step 1: Compute the offset relative to the head bone's rotation
        Vector3 rotatedOffset = headBone.rotation * positionOffset;

        // Step 2: Compute the target world position
        Vector3 targetWorldPos = headBone.position + rotatedOffset;

        // Step 2b: a wall the head reaches into moves the whole visible body back, not just the
        // camera. Holding only the camera back left it above the torso, so looking down at a
        // wall looked into the chest; shifted together, the head, camera and chest keep their
        // usual layout. Only the armature moves: the player's position and collider stay put.
        bool hasAnchor = TryClipAnchor(targetWorldPos, out Vector3 anchor);
        float allowedDistance = float.PositiveInfinity;
        if (hasAnchor)
        {
            Vector3 toTarget = targetWorldPos - anchor;
            float desiredDistance = toTarget.magnitude;
            if (desiredDistance > 0.0001f)
            {
                Vector3 direction = toTarget / desiredDistance;
                float clear = ProbeClearDistance(anchor, direction, desiredDistance);
                float needed = Mathf.Max(0f, desiredDistance - clear);
                heldBack = needed > heldBack
                    ? needed
                    : Mathf.MoveTowards(heldBack, needed, clipReturnSpeed * Time.deltaTime);
                float pushBack = Mathf.Min(heldBack, desiredDistance);
                allowedDistance = desiredDistance - pushBack;

                Vector3 shift = direction * -pushBack;
                shift.y = 0f;
                SetBodyShift(shift);
                targetWorldPos += shift;
            }
        }

        // Step 3: Convert to camera parent local space
        Vector3 targetLocalPos = playerCamera.transform.parent.InverseTransformPoint(targetWorldPos);

        // Step 4: Smoothly move the camera
        Vector3 easedLocalPos = Vector3.Lerp(
            playerCamera.transform.localPosition,
            targetLocalPos,
            Time.deltaTime * adjustSpeed
        );

        // Step 4b: sideways it may only trail a little. The spot in front of the face is clear of
        // the body in every pose, but the way there is not: strafing left and right quickly swings
        // the body a half turn, and a camera half a metre behind ended up inside the chest.
        Vector2 trail = Vector2.ClampMagnitude(
            new Vector2(easedLocalPos.x - targetLocalPos.x, easedLocalPos.z - targetLocalPos.z),
            maxSideLag
        );
        easedLocalPos.x = targetLocalPos.x + trail.x;
        easedLocalPos.z = targetLocalPos.z + trail.y;

        // Step 5: the lerp leaves the camera trailing its target, so the wall limit is also
        // applied to where it actually renders from. Only the position is held back, never the
        // rotation, so looking down against a wall still works.
        Vector3 easedWorldPos = playerCamera.transform.parent.TransformPoint(easedLocalPos);
        if (hasAnchor)
        {
            Vector3 fromAnchor = easedWorldPos - anchor;
            float easedDistance = fromAnchor.magnitude;
            // Trailing further out than the probe above reached: probe that far too, so only a
            // real wall holds the camera back.
            if (easedDistance > allowedDistance && easedDistance > 0.0001f)
            {
                float clear = ProbeClearDistance(anchor, fromAnchor / easedDistance, easedDistance);
                if (clear < easedDistance)
                    easedWorldPos = anchor + fromAnchor * (clear / easedDistance);
            }
        }

        playerCamera.transform.localPosition =
            playerCamera.transform.parent.InverseTransformPoint(easedWorldPos);
    }

    /// <summary>The eyes, from the head bone and in its own axes.</summary>
    public Vector3 EyeOffset => positionOffset;

    /// <summary>
    /// For scripts that turn the head after <see cref="AdjustHeight"/> has placed the camera in
    /// front of it: the camera goes along, by exactly as much as the eyes moved. Left behind it
    /// ended up inside the shoulder that swings in under the head. Stops at walls, and is undone
    /// before the next <see cref="AdjustHeight"/>.
    /// </summary>
    /// <param name="headPosition">The head bone, in the world, as AdjustHeight saw it.</param>
    /// <param name="headRotation">The same.</param>
    public void Follow(Vector3 headPosition, Quaternion headRotation)
    {
        // Only differs from zero where AdjustHeight did not run since; without this it would add up.
        playerCamera.transform.localPosition -= followed;
        Vector3 moved = headBone.position + headBone.rotation * positionOffset - (headPosition + headRotation * positionOffset);
        Vector3 wanted = playerCamera.transform.position + moved;
        if (TryClipAnchor(wanted, out Vector3 anchor))
        {
            Vector3 out_ = wanted - anchor;
            float distance = out_.magnitude;
            if (distance > 0.0001f)
                wanted = anchor + out_ * (ProbeClearDistance(anchor, out_ / distance, distance) / distance);
        }
        Transform parent = playerCamera.transform.parent;
        Vector3 local = parent.InverseTransformPoint(wanted);
        followed = local - playerCamera.transform.localPosition;
        playerCamera.transform.localPosition = local;
    }

    /// <summary>
    /// Moves the armature sideways by <paramref name="worldShift"/> from its rest x/z, leaving
    /// its height to ArmatureIK, which settles it onto the ground before this runs.
    /// </summary>
    private void SetBodyShift(Vector3 worldShift)
    {
        if (ArmatureParent == null)
            return;
        Transform parent = ArmatureParent.parent;
        Vector3 localShift = parent != null ? parent.InverseTransformVector(worldShift) : worldShift;
        Vector3 local = ArmatureParent.localPosition;
        local.x = armatureRestLocalXZ.x + localShift.x;
        local.z = armatureRestLocalXZ.y + localShift.z;
        ArmatureParent.localPosition = local;
    }

    /// <summary>
    /// The probe's start: on the capsule's centre line at the target's height, kept within the
    /// capsule. That point is inside the body, which physics keeps out of scenery, and the probe
    /// from it to the head is short and sideways, so it never passes through a floor. It does not
    /// depend on where the camera is, so the clamp cannot feed back into it.
    /// </summary>
    private bool TryClipAnchor(Vector3 target, out Vector3 anchor)
    {
        if (bodyCollider == null)
            bodyCollider = playerCamera.transform.root.GetComponentInChildren<CapsuleCollider>();
        if (bodyCollider == null)
        {
            anchor = default;
            return false;
        }

        // Inset by the probe's radius only: the centre line is inside the capsule right up to its
        // top, and the capsule's top sits just above the head. Insetting by the capsule radius put
        // the anchor ~0.3 m under the camera, so a blocked camera slid down toward the chest.
        // From the transform, not Collider.bounds: those only move on physics steps, while the
        // head is where the interpolated body is drawn this frame.
        Transform body = bodyCollider.transform;
        float halfHeight = bodyCollider.height * 0.5f * Mathf.Abs(body.lossyScale.y);
        float inset = Mathf.Min(clipRadius + clipSkin, halfHeight);
        anchor = body.TransformPoint(bodyCollider.center);
        anchor.y = Mathf.Clamp(target.y, anchor.y - halfHeight + inset, anchor.y + halfHeight - inset);
        return true;
    }

    /// <summary>
    /// How far from <paramref name="anchor"/> along <paramref name="direction"/> the camera can
    /// sit without ending up inside something, up to <paramref name="maxDistance"/>. The
    /// player's own colliders are skipped by hierarchy, so no layer setup is needed.
    /// </summary>
    private float ProbeClearDistance(Vector3 anchor, Vector3 direction, float maxDistance)
    {
        int count = Physics.SphereCastNonAlloc(
            anchor,
            clipRadius,
            direction,
            hitBuffer,
            maxDistance,
            clipMask,
            QueryTriggerInteraction.Ignore
        );

        Transform self = playerCamera.transform.root;
        float nearest = maxDistance;
        for (int i = 0; i < count; i++)
        {
            Collider collider = hitBuffer[i].collider;
            if (collider == null || collider.transform.IsChildOf(self))
                continue;
            float clear = hitBuffer[i].distance - clipSkin;
            if (clear < nearest)
                nearest = clear;
        }

        return Mathf.Max(0f, nearest);
    }
}
