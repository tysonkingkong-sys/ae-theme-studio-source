#!/bin/bash
# AE Theme Studio for Mac: gives After Effects its own colors back.
# (It also takes out the small script that brings the theme back when After Effects starts.)
exec bash "$(dirname "$0")/Apply theme.command" off
