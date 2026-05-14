"""
test_runner.py

A lightweight public demo runner.

This file uses a simple rule-based mock planner to simulate the behavior of
the private LLM semantic planner. The goal is to demonstrate the product-side
workflow:

Prompt -> Action JSON -> Demo validation
"""

import json
from typing import Any, Dict, List


def mock_llm_planner(prompt: str) -> List[Dict[str, Any]]:
    """
    A rule-based mock planner for public demo.

    In the private project, this layer can be replaced by an actual LLM planner.
    """
    if "全景" in prompt and "推近" in prompt:
        return [
            {
                "MovementType": "WideShot",
                "SubjectName": "全场",
                "Duration": 2.0,
                "Intensity": 0.4,
                "ApplyComposition": True,
                "LookAtOffsetY": 1.6
            },
            {
                "MovementType": "Push",
                "SubjectName": "主角A",
                "Duration": 2.5,
                "Intensity": 0.6,
                "ApplyComposition": False,
                "LookAtOffsetY": 1.6
            }
        ]

    if "悬疑" in prompt or "压迫感" in prompt:
        return [
            {
                "MovementType": "SuspensePreset",
                "SubjectName": "主角A",
                "Duration": 3.0,
                "Intensity": 0.8,
                "ApplyComposition": True,
                "LookAtOffsetY": 1.4
            }
        ]

    if "追踪" in prompt:
        return [
            {
                "MovementType": "Track",
                "SubjectName": "主角A",
                "Duration": 3.0,
                "Intensity": 0.7,
                "ApplyComposition": True,
                "LookAtOffsetY": 1.6
            }
        ]

    return [
        {
            "MovementType": "WideShot",
            "SubjectName": "全场",
            "Duration": 2.0,
            "Intensity": 0.3,
            "ApplyComposition": True,
            "LookAtOffsetY": 1.6
        }
    ]


def run_demo_cases(path: str = "demo_cases.json") -> None:
    """
    Load demo cases and print generated action JSON.
    """
    with open(path, "r", encoding="utf-8") as f:
        cases = json.load(f)

    for case in cases:
        prompt = case["prompt"]
        actions = mock_llm_planner(prompt)

        print("=" * 80)
        print(f"Case {case['id']}: {prompt}")
        print("Generated Actions:")
        print(json.dumps(actions, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    run_demo_cases()
