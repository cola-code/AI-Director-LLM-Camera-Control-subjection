# System Architecture

## 1. Overview

AI Director is designed as a two-layer camera-control system:

1. Semantic planning layer
2. Execution layer

The planning layer converts user intent into structured actions.

The execution layer receives these actions and controls Unity Cinemachine cameras.

## 2. Semantic Planning Layer

Input:

Natural-language cinematic prompt

Output example:

{
  "MovementType": "Push",
  "SubjectName": "主角A",
  "Duration": 2.5,
  "Intensity": 0.6,
  "ApplyComposition": false,
  "LookAtOffsetY": 1.6
}

Responsibilities:

- intent parsing
- shot type selection
- subject identification
- multi-action decomposition
- JSON field generation

## 3. Execution Layer

Unity-side components:

- CameraQueueManager
- CameraExecutor
- Cinemachine Virtual Camera
- Subject Binding Table
- Motion Constraint Module

Responsibilities:

- receive JSON
- validate required fields
- enqueue camera actions
- execute sequential shots
- apply movement and composition
- log execution result

## 4. Product Thinking

The core design goal is to make camera-control behavior:

- understandable
- editable
- reproducible
- testable

This allows the system to move from a one-off demo toward a product-like AI interaction workflow.

## 5. Future Improvements

- collision checking
- line-of-sight checking
- shot quality scoring
- user study
- real LLM planner integration
- web-based command panel
