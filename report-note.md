## Report human review

### How to use

- Add one entry per comment under the matching section. Copy the template below.
- Quote the exact sentence (or give the page / table / figure number) so it is easy to find.
- Leave **Status** as `Open`. Whoever fixes it sets it to `Fixed` and writes one line under **Change**.
- Rebuild the PDF after fixing (`report/`: run `pdflatex main.tex` three times; also run `bibtex main` if citations changed).
- Sections with no comments say `No comment`. Replace that line when you add one.

Template:

```
- **Comment:** <what should change, quote the text>
  - **Where:** <page / paragraph / table / figure>
  - **Reviewer:** <name>
  - **Status:** Open
  - **Change:** <filled in by whoever fixes it>
```

---

### 1. Introduction

#### 1.1 Background and Motivation

- **Comment:** Change "a field" to "an opponent". The word "field" is hard to understand in this context.
  - **Where:** p.6, first paragraph
  - **Reviewer:**
  - **Status:** Fixed
  - **Change:** Now reads "An opponent that is much faster than the player… an opponent that is much slower…". No other "field" remains in the report.
- **Comment:** Remove "Both miss… skill" (out of scope). Also remove the reference if it is not related.
  - **Where:** p.6, first paragraph
  - **Reviewer:**
  - **Status:** Fixed
  - **Change:** Sentence and its citation removed from the introduction.
- **Comment:** "DDA tries to keep a game in this state" → "balanced".
  - **Where:** p.6, first paragraph
  - **Reviewer:**
  - **Status:** Fixed
  - **Change:** Now reads "DDA tries to keep a game balanced by changing the challenge in response to the player".

#### 1.2 Approach and Contributions

- No comment

### 2. Related Work

- No comment

### 3. Problem, Objectives and Research Gaps

- No comment

### 4. Teamwork and Project Management

- **Comment:** Bring the tables to where they are mentioned, for easier navigation.
  - **Where:** Tables 2 and 3
  - **Reviewer:**
  - **Status:** Fixed
  - **Change:** Table 2 sits under 4.1 Task Distribution; Table 3 (phases) is right after the first paragraph of 4.3 Ideation and Timeline. Table 4 (inputs/outputs) is now also pinned after its first mention in 5.1.

### 5. Proposed Approach

- No comment

### 6. Implementation

- **Comment:** Remove all mention of Fun mode in the report.
  - **Where:** 6.3 User Interface, menu figure and text
  - **Reviewer:**
  - **Status:** Fixed
  - **Change:** Fun mode screenshot and caption replaced by the main menu only (Fig. 6); menu text no longer lists it. No "Fun mode" remains in the report.

### 7. Experimental Results and Evaluation

- No comment

### 8. Conclusion and Future Work

- No comment
- Open item (not a review comment): 8.2 Reflections still has a placeholder; each member adds a short personal reflection.

### Appendix / References

- No comment
