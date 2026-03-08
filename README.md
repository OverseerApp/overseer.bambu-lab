# BambuLab Machine Provider

## Overview

This plugin integrates [BambuLab](https://bambulab.com/) 3D printers with Overseer, enabling
real-time monitoring and control via the printer's MQTT API.

> **Note:** This plugin requires **LAN Mode**/**DEV Mode** to be enabled on the printer. It has been tested
> with the **X1 series** of printers. It may work with other single nozzle Bambu Lab machines that use the
> same MQTT protocol, but this has not been verified.

## Configuration

The following configuration values are required:

- **IP Address**: The IP address of the printer on your local network (e.g., `192.168.1.100`).
- **Serial Number**: The serial number of the printer, found in the printer's settings menu.
- **Access Code**: The LAN access code, found in the printer's Network settings under LAN Mode.
- **Webcam URL**: The URL of the printer's webcam stream.

## Features

- Real-time machine status monitoring via MQTT
- Temperature monitoring for the bed and nozzle heaters
- Job control (pause, resume, cancel)
- Progress tracking and time estimation

## Accessing Camera Feed

The built in camera of the **BambuLab** printers isn't accessible by a web browser since it uses `rtsps`. In order for Overseer to access the camera a proxy configured. This [`reddit`](https://www.reddit.com/r/BambuLab/comments/1ghnpgx/an_easy_way_to_get_your_x1c_camera_available/) post provides step by step instructions to setup web access
