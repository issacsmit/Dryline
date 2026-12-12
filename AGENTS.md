# Dryline Development Guidelines

## Design Philosophy

### Visual Guidance First, Leave Discovery to the User

Minimize instructional copy and defensive banners. Convey affordances through material depth, typography hierarchy, subtle motion, and hover states, leaving room for natural discovery. Add concise guidance copy only at truly necessary decision points.

### Occam's Razor

Every button, badge, hint, and overlay must justify its existence. Remove controls or duplicate entry points that do not earn their place.

## Git Workflow

- Check `git status -sb` and `git log -n 3 --oneline` before starting changes.
- Keep commits atomic using Conventional Commits (`feat:`, `fix:`, `perf:`, `refactor:`, `test:`, `docs:`) after verifying Release build and tests.
- Keep build outputs and local caches (`bin/`, `obj/`, `publish/`, `artifacts/`, `*.log`) ignored and out of version control.
