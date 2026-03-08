# Bambu Lab Machine Provider

## Overview

This plugin integrates [Bambu Lab](https://bambulab.com/) 3D printers with Overseer, enabling
real-time monitoring and control via the printer's MQTT API.

> **Note:** This plugin requires **LAN Mode** to be enabled on the printer. It has been tested
> with the **X1 series** of printers. It may work with other Bambu Lab machines that use the
> same MQTT protocol, but this has not been verified.

## Configuration

The following configuration values are required:

- **IP Address**: The IP address of the printer on your local network (e.g., `192.168.1.100`).
- **Serial Number**: The serial number of the printer, found in the printer's settings menu.
- **Access Code**: The LAN access code, found in the printer's Network settings under LAN Mode.

## Features

- Real-time machine status monitoring via MQTT
- Temperature monitoring for the bed and nozzle heaters
- Job control (pause, resume, cancel)
- Progress tracking and time estimation
