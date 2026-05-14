# AI Director: LLM-driven Camera Control Prototype

A lightweight public demo of an AI Director system.

This repository demonstrates a product-oriented AI application workflow:

Natural language cinematic intent -> structured Action JSON -> Python-side test runner -> Unity/Cinemachine execution layer.

The full Unity project is not included in this public repository. This repo only contains the sanitized interface design, demo cases, Python scripts, and architecture documentation.

## 1. Project Motivation

Traditional virtual camera control often relies on manual authoring, predefined rules, or direct user control.

However, non-expert users usually describe cinematic intent in natural language, for example:

- Make the opening feel suspenseful.
- Start with a wide shot, then slowly push toward the main character.
- Give me a close-up with pressure.

This project explores how an LLM-based planner can convert high-level cinematic intent into structured camera actions that can be executed by a Unity camera system.

## 2. System Pipeline

Natural Language Prompt
-> LLM Semantic Planner
-> Action JSON
-> Python Sender / Test Runner
-> Unity CameraQueueManager
-> CameraExecutor + Cinemachine
-> Camera Motion + Demo Log

## 3. Tech Stack

- Python
- JSON schema design
- UDP communication
- Unity
- Cinemachine
- C# execution layer
- Product demo testing
- Prompt-to-action workflow

## 4. Core Design

The system separates high-level semantic planning from low-level camera execution.

High-level planning layer:

- Parse user intent
- Decompose cinematic meaning
- Generate one or multiple camera actions
- Produce structured Action JSON

Low-level execution layer:

- Receive Action JSON
- Validate required fields
- Manage camera action queue
- Bind scene subjects
- Execute camera movement
- Record demo results

## 5. Example Prompt

Prompt:

先给一个全景，然后慢慢推近主角A

Expected action sequence:

[
  {
    "MovementType": "WideShot",
    "SubjectName": "全场",
    "Duration": 2.0,
    "Intensity": 0.4,
    "ApplyComposition": true,
    "LookAtOffsetY": 1.6
  },
  {
    "MovementType": "Push",
    "SubjectName": "主角A",
    "Duration": 2.5,
    "Intensity": 0.6,
    "ApplyComposition": false,
    "LookAtOffsetY": 1.6
  }
]

## 6. Demo Cases

The system currently uses six fixed natural-language demo cases:

1. 拍得像悬疑片开场一样，有一点不安和压迫感
2. 先给一个全景，然后慢慢推近主角A
3. 给我一个主角A的压迫感特写
4. 从全场切到主角A，再慢慢推进
5. 拍一个平静的开场镜头
6. 拍一个紧张追踪主角A的镜头

## 7. Repository Structure

AI-Director-LLM-Camera-Control/
- README.md
- action_schema.json
- demo_cases.json
- sender_demo.py
- test_runner.py
- sample_output_log.md
- .gitignore
- docs/
  - architecture.md

## 8. File Description

README.md:
Project overview, motivation, pipeline, and current status.

action_schema.json:
Defines the required JSON fields for one executable camera action.

demo_cases.json:
Stores six fixed natural-language demo cases and expected action sequences.

sender_demo.py:
A simple UDP sender that sends Action JSON to the Unity execution layer.

test_runner.py:
A lightweight test runner that simulates prompt-to-action generation.

sample_output_log.md:
Example output and manual validation log.

docs/architecture.md:
System architecture and product thinking documentation.

## 9. Current Status

Implemented in the prototype:

- Natural-language demo case design
- Action JSON schema
- Python sender
- Sequential camera-action queue concept
- Unity execution layer design
- Manual demo validation workflow

In progress:

- Collision-aware camera movement
- Line-of-sight checking
- Shot scoring function
- User study workflow
- Stronger semantic decomposition

## 10. Why This Project Matters

This project connects:

- User intent
- LLM semantic planning
- Backend-style structured data
- Execution queue
- Product testing
- Demo validation

It demonstrates the ability to translate an AI interaction concept into a runnable product prototype.
