using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace GRRP.Editor.Import
{
    static class MegaPlantProxy
    {
        public static PartMesh Cut(BuildResult merged, List<int> slots, long targetTriangles, out float error, out string message)
        {
            error = 0f;
            message = null;
            string builder = GeometryBaker.BuilderExecutable;
            if (!File.Exists(builder))
            {
                message = "GRRPBuilder.exe is missing";
                return null;
            }

            string folder = Path.Combine(Path.GetTempPath(), "GRRPProxy");
            Directory.CreateDirectory(folder);
            string id = Guid.NewGuid().ToString("N");
            string input = Path.Combine(folder, id + ".grrpin");
            string output = Path.Combine(folder, id + ".cut");
            try
            {
                var submeshes = new List<int[]>(slots.Count);
                var twoSided = new List<bool>(slots.Count);
                foreach (int slot in slots)
                {
                    submeshes.Add(merged.submeshes[slot]);
                    twoSided.Add(merged.materials[slot].foliage);
                }
                GeometryBaker.WriteBuilderInput(input, merged.vertices, merged.normals, merged.uv0, merged.colors, submeshes, twoSided);

                var info = new ProcessStartInfo(builder, $"lodcut \"{input}\" \"{output}\" {targetTriangles}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                using (var process = Process.Start(info))
                {
                    process.StandardOutput.ReadToEndAsync();
                    string stderr = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(900000))
                    {
                        process.Kill();
                        message = "proxy build timed out";
                        return null;
                    }
                    if (process.ExitCode != 0)
                    {
                        message = string.IsNullOrWhiteSpace(stderr) ? $"proxy build failed (exit code 0x{process.ExitCode:X8})" : stderr.Trim();
                        return null;
                    }
                }

                PartMesh part = BuilderCut.Read(output, out error);
                if (part == null)
                    message = "invalid proxy output";
                return part;
            }
            catch (Exception e)
            {
                message = e.Message;
                return null;
            }
            finally
            {
                File.Delete(input);
                File.Delete(output);
            }
        }
    }
}
