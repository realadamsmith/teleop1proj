using System;
using UnityEngine;

public sealed class SiteWorker : MonoBehaviour
{
    Animation player;
    Transform model, leftArm, rightArm;
    Quaternion leftRest, rightRest;
    Vector3 modelOrigin;
    string idle, walk, run, current;
    bool working, sampling;
    float gaitSpeed = 1f;

    public void Initialize(Transform character, AnimationClip[] clips)
    {
        model = character;
        modelOrigin = model.localPosition;
        var animator = model.GetComponent<Animator>();
        if (animator != null) animator.enabled = false;
        player = model.GetComponent<Animation>();
        if (player == null) player = model.gameObject.AddComponent<Animation>();
        player.playAutomatically = false;
        player.cullingType = AnimationCullingType.AlwaysAnimate;
        foreach (var clip in clips)
        {
            if (clip.name.StartsWith("__", StringComparison.Ordinal)) continue;
            if (!clip.legacy) throw new InvalidOperationException("Worker clips must use the Legacy import preset");
            player.AddClip(clip, clip.name);
            if (clip.name.EndsWith("Man_Idle", StringComparison.Ordinal)) idle = clip.name;
            if (clip.name.EndsWith("Man_Walk", StringComparison.Ordinal)) walk = clip.name;
            if (clip.name.EndsWith("Man_Run", StringComparison.Ordinal)) run = clip.name;
        }
        if (idle == null || walk == null || run == null)
            throw new InvalidOperationException("Worker asset is missing idle, walk or run animation");
        foreach (var bone in model.GetComponentsInChildren<Transform>())
        {
            if (bone.name == "UpperArm.L") leftArm = bone;
            if (bone.name == "UpperArm.R") rightArm = bone;
        }
        if (leftArm == null || rightArm == null) throw new InvalidOperationException("Worker arm bones unavailable");
        leftRest = leftArm.localRotation;
        rightRest = rightArm.localRotation;
        SetMotion(false, false, false, false, 1f);
    }

    public void SetMotion(bool moving, bool running, bool assembling, bool testing, float speed)
    {
        working = assembling;
        sampling = testing;
        string next = moving ? (running ? run : walk) : idle;
        gaitSpeed = moving ? Mathf.Clamp(speed / (running ? 2f : 1.4f), 0.6f, 1.8f) : 1f;
        if (next != current)
        {
            player.CrossFade(next, 0.18f);
            current = next;
        }
        player[current].speed = gaitSpeed;
    }

    void LateUpdate()
    {
        if (model == null) return;
        // Server motion owns world position; imported clips must never translate the actor.
        model.localPosition = modelOrigin;
        if (!working && !sampling) return;
        float swing = Mathf.Sin(Time.time * (sampling ? 3f : 5f)) * (sampling ? 8f : 14f);
        leftArm.localRotation = leftRest * Quaternion.Euler(-50f + swing, 0f, -20f);
        rightArm.localRotation = rightRest * Quaternion.Euler(-50f - swing, 0f, 20f);
    }
}
