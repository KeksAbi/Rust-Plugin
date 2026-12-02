@echo off
cd /d "%~dp0"

"%~dp0RustDedicated.exe" -batchmode -nographics ^
+server.ip 0.0.0.0 ^
+server.port 28015 ^
+server.queryport 28017 ^
+server.seed 12345 ^
+server.worldsize 4000 ^
+server.maxplayers 10 ^
+server.hostname "Build Practice" ^
+server.identity "BuildPractice" ^
+server.saveinterval 300 ^
+rcon.ip 127.0.0.1 ^
+rcon.port 28016 ^
+rcon.web 1 ^
+rcon.password "CHANGE_ME" ^
+creative.allusers false ^
+creative.freebuild true ^
+creative.freecraft true ^
+creative.freeplacement false ^
+creative.freerepair true ^
-logfile serverlog.txt

pause