---
title: Diagrams
layout: page.html
liquid: false
---
# Diagrams

[Formulas](formulas.md). One of each type of Mermaid, and the cases of `DiagramRenderer`.

## agentflow

```mermaid
agentflow LR
 A[Agent] --> B[Agent]
```

## architecture

```mermaid
architecture-beta
 group g(cloud)[G]
 service s(server)[S] in g
 service d(database)[D] in g
 s:R -- L:d
```

## block

```mermaid
block-beta
 columns 2
 a b c{"x"}
 a-->b
```

## c4

```mermaid
C4Context
 Person(a,"A")
 System_Ext(b,"B")
 Rel(a,b,"u")
```

## cjk

```mermaid
flowchart LR
 A[日本語のラベル]-->B[Ελληνικά]-->C[Emoji 🚀]
```

## class

```mermaid
classDiagram
 Animal <|-- Duck
 Animal : +int age
 class Duck{ +swim() }
 note "x"
```

## colors

```mermaid
flowchart LR
 A[Light]-->B[Dark]
 style A fill:#f9f
 style B fill:#111
```

## cynefin

```mermaid
cynefin-beta
 title C
 complex
  "One"
 clear
  "Two"
```

## er

```mermaid
erDiagram
 CUSTOMER ||--o{ ORDER : places
 CUSTOMER { string name PK }
```

## eventmodeling

```mermaid
eventmodeling
 tf 01 ui Screen
 tf 02 cmd Do
 tf 03 evt Done
```

## flowchart

```mermaid
flowchart LR
 A[Start] --> B{Choice}
 B -->|yes| C
 subgraph s
 C-->D
 end
 classDef x fill:#f00
 class A x
```

## gantt

```mermaid
gantt
 title G
 dateFormat YYYY-MM-DD
 section S
 A :a1, 2024-01-01, 30d
 B :crit, after a1, 5d
 C :active, 5d
 D :milestone, 1d
```

## gitgraph

```mermaid
gitGraph
 commit tag:"v1"
 branch dev
 commit
 checkout main
 merge dev
```

## info

```mermaid
info
```

## ishikawa

```mermaid
ishikawa-beta
 Problem
  People
   Training
  Tools
   Old
```

## journey

```mermaid
journey
 title J
 section S
  A: 5: Me
  B: 1: Me, You
```

## json

```mermaid
json
{ "a": 1, "b": [1, 2] }
```

## kanban

```mermaid
kanban
 t[Todo]
  x[Do]@{ priority: "High" }
```

## longtext

```mermaid
flowchart LR
 A[A long label with many words that wraps over several lines in the node]-->B
```

## mindmap

```mermaid
mindmap
 root((m))
  a
   c
  b
```

## packet

```mermaid
packet-beta
 0-15: "a"
 16-31: "b"
```

## pie

```mermaid
pie title Pets
 "Dogs" : 386
 "Cats" : 85
 "a" : 9
```

## quadrant

```mermaid
quadrantChart
 title t
 x-axis a --> b
 y-axis c --> d
 quadrant-1 q
 P: [0.3,0.6]
```

## radar

```mermaid
radar-beta
 axis a, b, c
 curve x{1,2,3}
```

## railroad

```mermaid
railroad-ebnf-beta
 digit = "0" | "1" ;
```

## requirement

```mermaid
requirementDiagram
 requirement r {
 id: 1
 text: t
 risk: high
 verifymethod: test
 }
 element e {
 type: s
 }
 e - satisfies -> r
```

## sankey

```mermaid
sankey-beta
 a,b,10
 b,c,4
```

## sequence

```mermaid
sequenceDiagram
 autonumber
 actor Z
 participant Alice
 Alice->>Bob: Hi
 Note right of Bob: n
 activate Bob
 loop x
 Bob-->>Alice: Hello
 end
 deactivate Bob
 rect rgb(1,2,3)
 Z->>Bob: q
 end
```

## state

```mermaid
stateDiagram-v2
 [*] --> Still
 Still --> [*]
 state C {
 a --> b
 }
 note right of Still : t
```

## swimlane

```mermaid
swimlane-beta LR
 subgraph a
  x[X]
 end
 subgraph b
  y[Y]
 end
 x --> y
```

## timeline

```mermaid
timeline
 title T
 section Q
 2002 : A : B
 2003 : C
```

## treemap

```mermaid
treemap-beta
 "A"
  "b": 10
  "c": 20
```

## treeview

```mermaid
treeView-beta
 "src"
  "a.cs"
  "b.cs"
```

## usecase

```mermaid
usecase-beta
 actor User
 User --> Login
```

## venn

```mermaid
venn-beta
 set A
 set B
 union A,B
```

## wardley

```mermaid
wardley-beta
 title W
 component A [0.8, 0.5]
 component B [0.4, 0.6]
 A -> B
```

## xychart

```mermaid
xychart-beta
 title "s"
 x-axis [a,b]
 bar [1,2]
 line [2,1]
```

## zenuml

```mermaid
zenuml
 A->B: hi
```
