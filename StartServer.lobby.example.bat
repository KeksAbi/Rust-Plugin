@echo off
cd /d "%~dp0"

"%~dp0RustDedicated.exe" -batchmode -nographics ^
+server.ip 0.0.0.0 ^
+server.port 28015 ^
+server.queryport 28017 ^
+server.levelurl "https://raw.githubusercontent.com/KeksAbi/Rust-Plugin/main/maps/lobby_v3.map" ^
+server.maxplayers 10 ^
+server.hostname "Lobby" ^
+server.identity "MainLobby" ^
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
