---
title: Collecting a reply's text through ICanGetText also collects the model's thinking
date: 2026-12-30
type: bug
component: LmCore messages / LmMultiTurn compaction
tags: [reasoning, thinking, ICanGetText, json, summary, max-tokens]
applies_when:
  - Code joins the text of a model's reply to parse it, show it or measure it
  - A one-shot call expects JSON and the model may be a thinking model
skip_when:
  - The code already picks TextMessage only, or shows thinking on purpose
source: "Fix for summaries cut off at their output limit, 2026-12-30"
status: applied
revalidate_when: ReasoningMessage stops implementing ICanGetText
---

## Problem
The compaction summarizer joined `reply.OfType<ICanGetText>()` and looked for the outermost `{` and `}`.
`ReasoningMessage` implements `ICanGetText` too, so readable thinking was part of that text. A brace in the
thinking moved the start of the JSON. A reply that was only thinking looked like an answer without JSON.

## What didn't work
- Reading the old log line. It said the call failed and gave the exception type. A reply that was all thinking and
  a reply with broken JSON looked the same.

## Solution
Leave thinking messages out before joining the text, and log the size of the answer and of the thinking apart
(`CheckpointSummaryReply`).

## Why it works
- Thinking counts toward `MaxToken`. A thinking model can reach the limit with an empty answer. Only the two sizes
  side by side show that; the token count alone does not.
- Repeating such a call unchanged can only fail the same way. It needs less thinking or more room.
